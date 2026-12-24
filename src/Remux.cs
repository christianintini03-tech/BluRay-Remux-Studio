// Motore integrato BDMV -> MKV: lettura delle clip della playlist nell'ordine, demux, packetizer,
// scrittura Matroska. In parallelo calcola le impronte dei payload sorgente (Digest.cs) per la verifica.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Brs
{
    public class TrackRun
    {
        public TrackPlan Plan;
        public int Number;
        public Packetizer Pk;
        public VideoDigest SrcVideo;
        public RawDigest SrcRaw;
        public SourceVideoScanner BlScan, ElScan;
        public MkvTrackHeader Header;
        public bool IsVideo { get { return Plan.Kind == "video"; } }
        public bool Hevc { get { return Plan.Coding == 0x24; } }
    }

    public class ProbeResult
    {
        public bool Ok;
        public List<string> Problems = new List<string>();
        public List<PmtStream> Pmt = new List<PmtStream>();
        public Dictionary<string, Packetizer> Packetizers = new Dictionary<string, Packetizer>();
        public bool CoreSeen;
        public long BytesRead, PsiCrcErrors, Unrouted;
        public Dictionary<int, PidStats> Stats = new Dictionary<int, PidStats>();
    }

    public class RemuxResult
    {
        public bool Ok, Cancelled;
        public string OutputPath = "";
        public List<string> Errors = new List<string>();
        public List<string> Warnings = new List<string>();
        public List<TrackRun> Tracks = new List<TrackRun>();
        public Dictionary<string, PidStats> PidStats = new Dictionary<string, PidStats>(); // "clip:pid"
        public Dictionary<string, long> Unrouted = new Dictionary<string, long>();         // "clip:pid" -> PES non assegnati
        public List<long> JoinsMs = new List<long>();                                       // inizio delle clip 2..n
        public List<string> PmtNotes = new List<string>();
        public long Clusters, Blocks, OutputBytes, ExcludedPes;
        public Ac3Run Ac3;   // traccia AC-3 italiana di compatibilita' aggiunta (null se l'opzione e' disattivata)
        // Hook di test: altera un frame prima della scrittura (simula un difetto del muxer).
        public static Func<int, long, byte[], byte[]> TestMutation;
    }

    public static class Remux
    {
        public const long ProbeBytesAnalysis = 16L << 20, ProbeBytesJob = 256L << 20;

        static string TrueHdClass(Pes p)
        {
            if (p.StreamIdExt == 0x76) return "core";
            if (p.StreamIdExt == 0x72) return "main";
            if (p.Length >= 6 && p.Data[0] == 0x0B && p.Data[1] == 0x77 && (p.Data[5] >> 3) <= 10) return "core";
            return "main";
        }

        public static Packetizer NewPacketizer(TrackPlan t)
        {
            switch (t.Coding)
            {
                case 0x24: return new VideoPacketizer(t, true, t.ElPid >= 0);
                case 0x1B: return new VideoPacketizer(t, false, false);
                case 0x81: return new Ac3Packetizer(t, false);
                case 0x84: case 0xA1: return new Ac3Packetizer(t, true);
                case 0x83: return t.Role == "core" ? (Packetizer)new Ac3Packetizer(t, false) : new TrueHdPacketizer(t);
                case 0x82: case 0x85: case 0x86: return new DtsPacketizer(t);
                case 0x80: return new LpcmPacketizer(t);
                case 0x90: return new PgsPacketizer(t);
            }
            return null;
        }

        // ---------------------------------------------------------------- estratto (collaudo)
        // Taglio senza ricodifica: si tengono le access unit video che PRECEDONO, in ordine di decodifica, il primo IRAP
        // con PTS >= N secondi (cosi' l'estratto finisce prima di un keyframe e inizia sul keyframe della clip);
        // audio e sottotitoli con PTS < PTS del taglio (sottotitoli per display set intero, deciso sul PCS).
        public class ExcerptPlan
        {
            // StartPts: PTS (90 kHz, dall'inizio della clip) dell'IRAP da cui parte l'estratto; i tempi dell'estratto
            // (CutPts, VideoPts) sono relativi a StartPts, quindi l'MKV inizia a 0.
            public long StartPts, CutPts = -1;
            public HashSet<long> VideoPts = new HashSet<long>();
            public double RequestedSeconds, RequestedStart;
            public long BytesScanned;
            public string Error = "";
        }

        static bool IsHevcIrap(byte[] d, int len)
        {
            for (int i = 0; i + 3 < len; i++)
            {
                if (d[i] == 0 && d[i + 1] == 0 && d[i + 2] == 1)
                {
                    int t = (d[i + 3] >> 1) & 0x3F;
                    if (t < 32) return t >= 16 && t <= 21;   // primo NAL di slice: IRAP se BLA/IDR/CRA
                    i += 2;
                }
            }
            return false;
        }

        public static ExcerptPlan PlanExcerpt(Title t, double seconds, CancelFlag c) { return PlanExcerpt(t, 0, seconds, c); }

        // start > 0: l'estratto parte dal primo IRAP con PTS >= start; le immagini "leading" (PTS precedente all'IRAP,
        // che possono riferirsi al GOP precedente) sono escluse.
        public static ExcerptPlan PlanExcerpt(Title t, double start, double seconds, CancelFlag c)
        {
            ExcerptPlan ex = new ExcerptPlan { RequestedSeconds = seconds, RequestedStart = start };
            TrackPlan v = t.Tracks.FirstOrDefault(x => x.Kind == "video");
            if (v == null || v.Coding != 0x24) { ex.Error = "estratto previsto solo per video HEVC"; return ex; }
            ClipRef clip = t.Clips[0];
            long in90 = clip.In * 2, startTarget = (long)Math.Round(start * 90000), len = (long)Math.Round(seconds * 90000);
            BdavDemuxer dm = new BdavDemuxer(clip.Path, c);
            dm.WantTable = new bool[8192]; dm.WantTable[v.Pid] = true;
            dm.MaxBytes = 16L << 30;
            dm.DiscardPartialOnStop = true;
            bool first = true; long startAbs = -1;
            dm.OnPes = p =>
            {
                if (dm.StopRequested) return;
                long pts = Map(p.Pts, in90, 0);
                bool irap = IsHevcIrap(p.Data, p.Length);
                if (first) { first = false; if (start <= 0 && !irap) { ex.Error = "keyframe (IRAP) non dimostrabile nel primo PES video: estratto non eseguibile (anche NAL a cavallo di PES); usare il remux completo"; dm.StopRequested = true; return; } }
                if (pts < 0) { ex.Error = "PES video senza PTS valido per il taglio: estratto non eseguibile; usare il remux completo"; dm.StopRequested = true; return; }
                if (startAbs < 0)
                {
                    if (irap && pts >= startTarget) startAbs = pts; else return;
                }
                if (pts < startAbs) return;   // leading picture del GOP precedente
                long rel = pts - startAbs;
                if (irap && rel >= len && ex.VideoPts.Count > 0) { ex.CutPts = rel; dm.StopRequested = true; return; }
                ex.VideoPts.Add(rel);
            };
            dm.Run();
            ex.BytesScanned = dm.BytesRead;
            ex.StartPts = Math.Max(0, startAbs);
            if (ex.Error.Length == 0 && startAbs < 0) ex.Error = "nessun keyframe trovato dopo " + start + " s";
            else if (ex.Error.Length == 0 && ex.CutPts < 0) ex.Error = "nessun keyframe trovato " + seconds + " s dopo l'inizio dell'estratto";
            return ex;
        }

        public static Title ExcerptTitle(Title t, ExcerptPlan ex)
        {
            double s0 = ex.StartPts / 90000.0;
            Title e = new Title
            {
                Kind = t.Kind, SourcePath = t.SourcePath, Name = t.Name, DisplayName = t.DisplayName + " (estratto di collaudo)",
                MplsPath = t.MplsPath, StnSummary = t.StnSummary, Duration = ex.CutPts / 90000.0, Scanned = t.Scanned, Flags = t.Flags
            };
            e.Clips.Add(t.Clips[0]);
            e.Tracks.AddRange(t.Tracks);
            e.Chapters.AddRange(t.Chapters.Where(x => x >= s0 - 0.0005 && x - s0 < e.Duration - 0.0005).Select(x => Math.Max(0, x - s0)));
            e.Notes.AddRange(t.Notes); e.Problems.AddRange(t.Problems); e.Blockers.AddRange(t.Blockers);
            e.Excluded = new HashSet<string>(t.Excluded);
            return e;
        }


        // PES audio che inizia con un frame decodificabile da solo.
        static bool AudioSyncStart(Pes p)
        {
            byte[] d = p.Data; int n = p.Length;
            if (n >= 2 && d[0] == 0x0B && d[1] == 0x77) return true;                                        // AC-3 / E-AC-3 (anche core TrueHD)
            if (n >= 8 && d[4] == 0xF8 && d[5] == 0x72 && d[6] == 0x6F && d[7] == 0xBA) return true;      // TrueHD con major sync
            if (n >= 4 && d[0] == 0x7F && d[1] == 0xFE && d[2] == 0x80 && d[3] == 0x01) return true;      // core DTS
            return false;
        }
        static long Map(long ts, long in90, long off90)
        {
            if (ts < 0) return -1;
            if (ts < in90 - (1L << 32)) ts += 1L << 33;
            return ts - in90 + off90;
        }

        // Ritorna false se nessuna traccia ha ricevuto il PES (es. core AC-3 comparso dopo il probe):
        // il chiamante lo conta e la verifica lo considera dato perso.
        static bool Route(Pes p, List<TrackRun> runs, Action<TrackRun, Pes, bool> deliver)
        {
            bool any = false;
            foreach (TrackRun r in runs)
            {
                if (r.Plan.Pid == p.Pid)
                {
                    if (r.Plan.Coding == 0x83 && TrueHdClass(p) != r.Plan.Role) continue;
                    deliver(r, p, false); any = true;
                }
                else if (r.Plan.ElPid == p.Pid) { deliver(r, p, true); any = true; }
            }
            return any;
        }

        static bool[] WantTable(IEnumerable<TrackRun> runs)
        {
            bool[] w = new bool[8192];
            foreach (TrackRun r in runs) { if (r.Plan.Pid >= 0) w[r.Plan.Pid] = true; if (r.Plan.ElPid >= 0) w[r.Plan.ElPid] = true; }
            return w;
        }

        // Lettura iniziale della prima clip: PMT, parametri dei codec (SPS, canali...), presenza RPU/HDR10+.
        public static ProbeResult Probe(Title t, long maxBytes, CancelFlag c, bool fullRead = false)
        {
            ProbeResult pr = new ProbeResult();
            ClipRef clip = t.Clips[0];
            List<TrackRun> runs = new List<TrackRun>();
            foreach (TrackPlan tp in t.Tracks)
            {
                if (!tp.Supported) continue;
                Packetizer pk = NewPacketizer(tp);
                if (pk == null) continue;
                pk.ProbeOnly = true; pk.Plan = tp;
                runs.Add(new TrackRun { Plan = tp, Pk = pk });
                pr.Packetizers[tp.Key] = pk;
            }
            BdavDemuxer dm = new BdavDemuxer(clip.Path, c);
            dm.MaxBytes = maxBytes;
            dm.DiscardPartialOnStop = true;   // il probe non consegna al parser le code PES oltre la finestra
            dm.WantTable = WantTable(runs);
            dm.OnPes = p =>
            {
                if (!Route(p, runs, (r, pes, el) =>
                {
                    if (r.Plan.Coding == 0x83 && r.Plan.Role == "core") pr.CoreSeen = true;
                    if (el) ((VideoPacketizer)r.Pk).PushEl(pes); else r.Pk.Push(pes);
                })) pr.Unrouted++;
                bool mainReady = runs.Where(r => r.Plan.Kind != "subtitle" && r.Plan.Role != "core").All(r => r.Pk.Ready || r.Pk.Fatal);
                bool coreDone = runs.Where(r => r.Plan.Role == "core").All(r => r.Pk.Ready || r.Pk.Fatal);
                // doppio strato: attende almeno un'AU EL accoppiata e una RPU (servono a ricavare/controllare la configurazione DV)
                bool dvDone = runs.Where(r => r.Plan.Kind == "video" && r.Plan.ElPid >= 0).All(r => { VideoPacketizer v = (VideoPacketizer)r.Pk; return (v.ElAus > 0 && v.RpuNals > 0) || v.Fatal; });
                // HEVC mono-strato senza descrittore: il parser differisce l'ultimo NAL
                // fino al prossimo start code. Non fermare la scansione appena si legge il PPS:
                // una RPU poco dopo puo' rendere non supportato il remux senza configurazione.
                bool singleLayerChecked = runs.Where(r => r.IsVideo && r.Plan.Coding == 0x24 && r.Plan.ElPid < 0)
                    .All(r => r.Pk.Fatal || r.Pk.Frames > 0 || r.Plan.HasRpu || dm.Streams.Any(ps => ps.Pid == r.Plan.Pid && ps.Dovi.Found));
                if (!fullRead && mainReady && (dvDone || dm.BytesRead >= (32L << 20)) &&
                    (coreDone || dm.BytesRead >= (8L << 20)) &&
                    (singleLayerChecked || dm.BytesRead >= ProbeBytesAnalysis)) dm.StopRequested = true;
            };
            try { dm.Run(); }
            catch (EncryptedSourceException ex) { pr.Problems.Add(ex.Message); return pr; }
            catch (OperationCancelled) { throw; }
            catch (Exception ex) { pr.Problems.Add("Lettura della clip " + clip.Name + " non riuscita: " + ex.Message); return pr; }
            pr.BytesRead = dm.BytesRead; pr.Stats = dm.Stats; pr.PsiCrcErrors = dm.PsiCrcErrors;
            pr.Pmt = dm.Streams;
            foreach (TrackRun r in runs)
            {
                var video = r.Pk as VideoPacketizer;
                if (video != null && dm.StoppedBeforeEof) video.EndProbeWindow();
                else r.Pk.EndClip();
            }
            foreach (TrackRun r in runs)
            {
                foreach (string e in r.Pk.Errors) pr.Problems.Add(e);
                if (!r.Pk.Ready && r.Plan.Kind != "subtitle" && !(r.Plan.Role == "core" && !pr.CoreSeen))
                    pr.Problems.Add(r.Plan.Describe() + ": parametri del codec non trovati nei primi " + PathUtil.Bytes(dm.BytesRead) + " della clip " + clip.Name);
            }
            pr.Ok = pr.Problems.Count == 0;
            return pr;
        }

        // Applica alla pianificazione cio' che si legge dal PMT e dal probe.
        public static void ApplyProbe(Title t, ProbeResult pr)
        {
            foreach (TrackPlan tp in t.Tracks)
            {
                PmtStream ps = pr.Pmt.FirstOrDefault(x => x.Pid == tp.Pid);
                if (ps != null) tp.StreamType = ps.StreamType;
                if (tp.Kind == "video")
                {
                    PmtStream el = tp.ElPid >= 0 ? pr.Pmt.FirstOrDefault(x => x.Pid == tp.ElPid) : null;
                    DoviConfig d = (ps != null && ps.Dovi.Found) ? ps.Dovi : (el != null && el.Dovi.Found ? el.Dovi : null);
                    if (d != null) tp.Dovi = d.Clone();
                    VideoPacketizer vp = Get(pr, tp) as VideoPacketizer;
                    if (vp != null)
                    {
                        tp.HasRpu = tp.HasRpu || vp.Plan.HasRpu;
                        if (vp.SpsInfo != null) { tp.Width = vp.SpsInfo.Width; tp.Height = vp.SpsInfo.Height; tp.BitDepth = vp.SpsInfo.BitDepthLuma; }
                        tp.HasMastering = vp.Sei.Mastering != null; tp.HasCll = vp.Sei.MaxCll >= 0; tp.HasHdr10Plus = vp.Sei.Hdr10Plus > 0;
                    }
                }
                else
                {
                    FramedAudio fa = Get(pr, tp) as FramedAudio;
                    if (fa != null) { tp.SampleRate = fa.SampleRate; tp.Channels = fa.Channels; }
                    LpcmPacketizer lp = Get(pr, tp) as LpcmPacketizer;
                    if (lp != null) { tp.SampleRate = lp.SampleRate; tp.Channels = lp.Channels; tp.BitDepth = lp.BitDepth; }
                }
            }
        }

        static Packetizer Get(ProbeResult pr, TrackPlan tp) { Packetizer p; return pr.Packetizers.TryGetValue(tp.Key, out p) ? p : null; }

        public static byte[] DoviRecord(DoviConfig d, bool elInTrack)
        {
            byte[] r = new byte[24];
            r[0] = (byte)d.VersionMajor; r[1] = (byte)d.VersionMinor;
            int el = elInTrack ? 1 : d.El, bl = 1, rpu = d.Rpu;
            int v = (d.Profile << 9) | (d.Level << 3) | (rpu << 2) | (el << 1) | bl;
            r[2] = (byte)(v >> 8); r[3] = (byte)v;
            r[4] = (byte)(d.Compat << 4);
            return r;
        }

        static ulong FrameNs(int rate)
        {
            switch (rate)
            {
                case 1: return 41708333; case 2: return 41666667; case 3: return 40000000; case 4: return 33366667;
                case 6: return 20000000; case 7: return 16683333;
            }
            return 0;
        }

        // pr: risultato di Probe(t, ProbeBytesJob) gia' applicato al titolo (Analyzer.ApplyScan).
        public static RemuxResult Run(Title t, ProbeResult pr, string outPath, CancelFlag c, JobState st, ExcerptPlan excerpt = null)
        {
            RemuxResult R = new RemuxResult();
            R.OutputPath = outPath;
            if (!pr.Ok) { R.Errors.AddRange(pr.Problems); return R; }

            // tracce di uscita
            int num = 1;
            foreach (TrackPlan tp in t.Tracks)
            {
                if (!tp.Supported) { R.Errors.Add("Traccia non supportata: " + tp.Describe() + " - " + tp.Reason); continue; }
                if (tp.Role == "core" && !pr.CoreSeen) { R.Warnings.Add("Nessun core AC-3 incorporato trovato per " + tp.Describe() + " nella prima clip: traccia core non creata."); tp.Notes.Add("core assente"); continue; }
                Packetizer probePk = Get(pr, tp);
                TrackRun r = new TrackRun { Plan = tp, Number = num++, Pk = NewPacketizer(tp) };
                r.Pk.TrackNumber = r.Number;
                if (excerpt != null && r.Pk is VideoPacketizer) ((VideoPacketizer)r.Pk).RequireAlignedPes = true;
                MkvTrackHeader h = new MkvTrackHeader();
                h.Number = r.Number; h.Lang = tp.Lang; h.Name = tp.Name;
                if (r.IsVideo)
                {
                    VideoPacketizer vp = (VideoPacketizer)probePk;
                    h.Type = 1; h.CodecId = r.Hevc ? MkvIds.Hevc : MkvIds.Avc;
                    h.CodecPrivate = vp.CodecPrivate;
                    h.Width = tp.Width > 0 ? tp.Width : StnWidth(tp); h.Height = tp.Height > 0 ? tp.Height : StnHeight(tp);
                    h.DefaultDurationNs = FrameNs(tp.StnRate);
                    if (r.Hevc && vp.SpsInfo != null)
                    {
                        HevcSps s = vp.SpsInfo;
                        h.BitsPerChannel = s.BitDepthLuma;
                        if (s.VuiParsed && s.ColourDescription) { h.Primaries = s.Primaries; h.Transfer = s.Transfer; h.Matrix = s.Matrix; h.Range = s.FullRange ? 2 : 1; }
                        else R.Warnings.Add("VUI/colore dell'SPS non interpretati (" + (s.VuiError.Length > 0 ? s.VuiError : "assenti") + "): elementi Colour non scritti, i metadati restano nel flusso video.");
                        if (vp.Sei.Mastering != null) h.Mastering = vp.Sei.Mastering;
                        if (vp.Sei.MaxCll >= 0) { h.MaxCll = vp.Sei.MaxCll; h.MaxFall = vp.Sei.MaxFall; }
                    }
                    if (tp.Dovi.Found)
                    {
                        h.DoviRecord = DoviRecord(tp.Dovi, tp.ElPid >= 0);
                        h.DoviType = tp.Dovi.Profile > 7 ? MkvIds.DvvC : MkvIds.DvcC;
                    }
                    r.SrcVideo = new VideoDigest();
                    r.BlScan = new SourceVideoScanner(r.SrcVideo, r.Hevc, false);
                    if (tp.ElPid >= 0) r.ElScan = new SourceVideoScanner(r.SrcVideo, true, true);
                }
                else if (tp.Kind == "audio")
                {
                    h.Type = 2;
                    switch (tp.Coding)
                    {
                        case 0x81: h.CodecId = MkvIds.Ac3; break;
                        case 0x84: case 0xA1: h.CodecId = MkvIds.Eac3; break;
                        case 0x83: h.CodecId = tp.Role == "core" ? MkvIds.Ac3 : MkvIds.TrueHd; break;
                        case 0x80: h.CodecId = MkvIds.PcmBig; h.BitDepth = tp.BitDepth; break;
                        default: h.CodecId = MkvIds.Dts; break;
                    }
                    h.SampleRate = tp.SampleRate; h.Channels = tp.Channels;
                    r.SrcRaw = new RawDigest();
                }
                else
                {
                    h.Type = 17; h.CodecId = MkvIds.Pgs; r.SrcRaw = new RawDigest();
                }
                h.Default = tp.Default; h.Forced = tp.Forced;
                r.Header = h;
                R.Tracks.Add(r);
            }
            if (R.Errors.Count > 0) return R;
            if (!R.Tracks.Any(x => x.IsVideo)) { R.Errors.Add("Nessuna traccia video principale."); return R; }

            // traccia AC-3 italiana di compatibilita': numero successivo all'ultima traccia, le altre restano identiche
            if (!string.IsNullOrEmpty(t.Ac3SourceKey))
            {
                TrackRun src = R.Tracks.FirstOrDefault(x => x.Plan.Key == t.Ac3SourceKey);
                string why;
                TrackPlan chk = Ac3Option.Source(t, out why);
                if (src == null || chk == null || chk.Key != t.Ac3SourceKey) { R.Errors.Add("Traccia AC-3 italiana di compatibilita' non creabile: " + (why.Length > 0 ? why : "sorgente " + t.Ac3SourceKey + " non presente tra le tracce copiate")); return R; }
                MkvTrackHeader ah = new MkvTrackHeader { Number = num, Type = 2, CodecId = MkvIds.Ac3, Lang = "ita", Name = Ac3Option.TrackName(src.Plan), SampleRate = Ac3Converter.Rate, Channels = 6, Default = false, Forced = false };
                try { R.Ac3 = new Ac3Run { Number = num, Source = src, Header = ah, Conv = new Ac3Converter(num) }; }
                catch (Exception ex) { R.Errors.Add(ex.Message); return R; }
            }

            MkvWriter w = null;
            try
            {
                w = new MkvWriter(outPath);
                w.VideoTrack = R.Tracks.First(x => x.IsVideo).Number;
                foreach (TrackRun r in R.Tracks) r.Header.Uid = w.NewUid();
                List<MkvTrackHeader> headers = R.Tracks.Select(x => x.Header).ToList();
                if (R.Ac3 != null) { R.Ac3.Header.Uid = w.NewUid(); headers.Add(R.Ac3.Header); }
                w.Begin(t.DisplayName, headers, t.Chapters);

                // buffer di interleaving: frame per traccia, emessi in ordine di DTS/PTS
                Dictionary<int, Queue<MuxFrame>> q = R.Tracks.ToDictionary(x => x.Number, x => new Queue<MuxFrame>());
                if (R.Ac3 != null) q[R.Ac3.Number] = new Queue<MuxFrame>();
                long maxOrder = long.MinValue, seq = 0;
                Action<List<MuxFrame>> addAc3 = list => { foreach (MuxFrame o in list) { o.Seq = seq++; q[R.Ac3.Number].Enqueue(o); R.Ac3.Frames++; } };
                Action<bool> drain = all =>
                {
                    while (true)
                    {
                        Queue<MuxFrame> best = null; long bt = long.MaxValue;
                        foreach (Queue<MuxFrame> qq in q.Values)
                            if (qq.Count > 0 && qq.Peek().Dts < bt) { bt = qq.Peek().Dts; best = qq; }
                        if (best == null) break;
                        if (!all && (maxOrder == long.MinValue || bt > maxOrder - 270000)) break;
                        MuxFrame f = best.Dequeue();
                        byte[] data = f.Data;
                        if (RemuxResult.TestMutation != null) data = RemuxResult.TestMutation(f.Track, f.Seq, data);
                        w.Write(f.Track, Ms(f.Pts), f.Key, data, 0);
                    }
                };
                foreach (TrackRun r in R.Tracks)
                {
                    TrackRun rr = r;
                    bool feedsAc3 = R.Ac3 != null && R.Ac3.Source == r;
                    r.Pk.Emit = f =>
                    {
                        f.Seq = seq++; q[f.Track].Enqueue(f); if (f.Dts > maxOrder) maxOrder = f.Dts;
                        if (feedsAc3) addAc3(R.Ac3.Conv.Push(f.Data, f.Pts));   // stesso frame copiato invariato nella sua traccia
                    };
                }

                long off90 = 0;
                long totalBytes = t.Clips.Sum(x => x.Size), doneBytes = 0;
                if (excerpt != null && (excerpt.CutPts < 0 || t.Clips.Count != 1)) throw new InvalidOperationException("estratto non pianificato o titolo con piu' clip");
                // estratto: PID dei sottotitoli e stato del display set corrente; PTS massimo visto per i PID audio/video
                HashSet<int> subPids = new HashSet<int>(R.Tracks.Where(x => x.Plan.Kind == "subtitle").Select(x => x.Plan.Pid));
                Dictionary<int, bool> dsAccepted = new Dictionary<int, bool>(), lastAudio = new Dictionary<int, bool>();
                HashSet<int> started = new HashSet<int>();
                HashSet<int> thdPids = new HashSet<int>(R.Tracks.Where(x => x.Plan.Coding == 0x83).Select(x => x.Plan.Pid));
                HashSet<int> lpcmPids = new HashSet<int>(R.Tracks.Where(x => x.Plan.Coding == 0x80).Select(x => x.Plan.Pid));
                Dictionary<int, long> maxSeen = new Dictionary<int, long>();
                foreach (TrackRun r in R.Tracks.Where(x => x.Plan.Kind != "subtitle")) { maxSeen[r.Plan.Pid] = long.MinValue; if (r.Plan.ElPid >= 0) maxSeen[r.Plan.ElPid] = long.MinValue; }
                for (int ci = 0; ci < t.Clips.Count; ci++)
                {
                    ClipRef clip = t.Clips[ci];
                    long in90 = clip.In * 2 + (excerpt != null ? excerpt.StartPts : 0);
                    Tools.Phase(st, "Remux clip " + (ci + 1) + "/" + t.Clips.Count + ": " + clip.Name + ".m2ts");
                    BdavDemuxer dm = new BdavDemuxer(clip.Path, c);
                    dm.WantTable = WantTable(R.Tracks);
                    if (excerpt != null) dm.DiscardPartialOnStop = true;
                    Func<Pes, bool> accept = p =>
                    {
                        if (excerpt == null) return true;
                        if (dm.StopRequested) return false;
                        bool ok;
                        if (subPids.Contains(p.Pid))
                        {
                            if (p.Length > 0 && p.Data[0] == 0x16)
                            {
                                bool inRange = p.Pts >= 0 && p.Pts < excerpt.CutPts;
                                // a meta' film il primo display set accettato deve essere un inizio di epoca o un punto di acquisizione
                                // (composition_state 0x80 / 0x40): un display set "normale" dipenderebbe da dati precedenti al taglio
                                if (inRange && excerpt.StartPts > 0 && !started.Contains(p.Pid))
                                {
                                    int state = p.Length >= 11 ? p.Data[10] & 0xC0 : 0;
                                    if (state == 0) inRange = false; else started.Add(p.Pid);
                                }
                                dsAccepted[p.Pid] = inRange;
                            }
                            bool a; ok = dsAccepted.TryGetValue(p.Pid, out a) && a;
                        }
                        else
                        {
                            bool video = R.Tracks.Any(x => x.IsVideo && (x.Plan.Pid == p.Pid || x.Plan.ElPid == p.Pid));
                            if (video)
                            {
                                if (!p.HasPts) throw new InvalidDataException("estratto HEVC non supportato con video a cavallo di PES (PES senza PTS); usare il remux completo");
                                ok = excerpt.VideoPts.Contains(p.Pts);
                            }
                            else
                            {
                                // PES audio senza PTS: segue la decisione del PES precedente dello stesso PID
                                int akey = p.Pid * 4 + (thdPids.Contains(p.Pid) && TrueHdClass(p) == "core" ? 1 : 0);
                                bool prev; lastAudio.TryGetValue(akey, out prev);
                                // estratto dall'inizio: come nel remux completo vale anche un PTS presente ma anteriore all'In_time
                                ok = !p.HasPts ? prev : (p.Pts < excerpt.CutPts && (p.Pts >= 0 || excerpt.StartPts == 0));
                                // a meta' film si parte da un PES allineato a un sync del codec (TrueHD: major sync)
                                if (ok && excerpt.StartPts > 0 && !started.Contains(akey))
                                {
                                    if (lpcmPids.Contains(p.Pid) || AudioSyncStart(p)) started.Add(akey); else ok = false;
                                }
                                lastAudio[akey] = ok;
                            }
                            if (p.Pts > maxSeen[p.Pid]) maxSeen[p.Pid] = p.Pts;
                            // fine lettura: tutti i flussi audio/video oltre il taglio di almeno 5 s
                            if (maxSeen.Values.All(x => x >= excerpt.CutPts + 5 * 90000)) dm.StopRequested = true;
                        }
                        return ok;
                    };
                    long baseDone = doneBytes;
                    dm.OnProgress = (done, tot) => { if (st != null && totalBytes > 0) st.Progress = 100.0 * (baseDone + done) / totalBytes; };
                    string clipName = (ci + 1) + "-" + clip.Name;
                    if (ci > 0) R.JoinsMs.Add(Ms(off90));
                    dm.OnPes = p =>
                    {
                        p.Pts = Map(p.Pts, in90, off90);
                        p.Dts = Map(p.Dts, in90, off90);
                        if (!accept(p)) return;
                        bool routed = Route(p, R.Tracks, (r, pes, el) =>
                        {
                            if (r.IsVideo)
                            {
                                if (el) { r.ElScan.Write(pes.Data, 0, pes.Length); ((VideoPacketizer)r.Pk).PushEl(pes); }
                                else
                                {
                                    r.BlScan.Write(pes.Data, 0, pes.Length);
                                    if (pes.Pts >= 0) r.SrcVideo.Times.AddLong(Ms(pes.Pts));
                                    r.Pk.Push(pes);
                                }
                            }
                            else
                            {
                                int skip = r.Plan.Coding == 0x80 ? Math.Min(4, pes.Length) : 0;
                                r.SrcRaw.Data.Add(pes.Data, skip, pes.Length - skip);
                                bool timed = r.Plan.Kind == "subtitle" ? (pes.Length > 0 && pes.Data[0] == 0x16) : r.Plan.Coding == 0x80;
                                if (timed && pes.HasPts) r.SrcRaw.Times.AddLong(Ms(pes.Pts));
                                if (pes.HasPts)   // anche negativo: primo PES poco prima dell'In_time
                                {
                                    long ms = Ms(pes.Pts);
                                    if (r.SrcRaw.FirstMs == long.MinValue) r.SrcRaw.FirstMs = ms;
                                    r.SrcRaw.LastMs = ms;
                                }
                                r.Pk.Push(pes);
                            }
                        });
                        if (!routed && t.Excluded.Count > 0 && t.Excluded.Contains("0x" + p.Pid.ToString("x4") + ":" + (thdPids.Contains(p.Pid) ? TrueHdClass(p) : "main"))) { R.ExcludedPes++; routed = true; }
                        if (!routed)
                        {
                            string key = clipName + ":0x" + p.Pid.ToString("x4");
                            long n; R.Unrouted.TryGetValue(key, out n); R.Unrouted[key] = n + 1;
                        }
                        drain(false);
                    };
                    dm.Run();
                    if (dm.PsiCrcErrors > 0) R.Warnings.Add("Clip " + clipName + ": " + dm.PsiCrcErrors + " sezioni PAT/PMT con CRC errato ignorate.");
                    foreach (TrackRun r in R.Tracks)
                    {
                        VideoPacketizer vp = r.Pk as VideoPacketizer;
                        if (vp != null)
                            vp.AllowTrailingEos = excerpt == null && ci == t.Clips.Count - 1 && !dm.StoppedBeforeEof && !dm.StopRequested;
                        r.Pk.EndClip();
                    }
                    foreach (KeyValuePair<int, PidStats> kv in dm.Stats)
                        if (R.Tracks.Any(r => r.Plan.Pid == kv.Key || r.Plan.ElPid == kv.Key)) R.PidStats[clipName + ":0x" + kv.Key.ToString("x4")] = kv.Value;
                    if (dm.PmtChanged) R.Errors.Add("PMT modificato all'interno della clip " + clipName + ": non supportato");
                    foreach (TrackRun r in R.Tracks)
                    {
                        bool present = dm.Streams.Any(s => s.Pid == r.Plan.Pid) && (r.Plan.ElPid < 0 || dm.Streams.Any(s => s.Pid == r.Plan.ElPid));
                        if (!present) R.Errors.Add("Clip " + clipName + ": PID della traccia " + r.Plan.Describe() + " assente dal PMT");
                    }
                    off90 += (clip.Out - clip.In) * 2;
                    doneBytes += clip.Size;
                    if (R.Tracks.Any(r => r.Pk.Fatal)) break;
                }
                foreach (TrackRun r in R.Tracks) { r.Pk.Finish(); R.Errors.AddRange(r.Pk.Errors); R.Warnings.AddRange(r.Pk.Warnings); }
                if (R.Ac3 != null)
                {
                    addAc3(R.Ac3.Conv.Flush());
                    Ac3Converter cv = R.Ac3.Conv;
                    R.Warnings.Add("Traccia AC-3 italiana di compatibilita' (n. " + R.Ac3.Number + "): convertita da " + R.Ac3.Source.Plan.Describe() + " (" + cv.DecLayout + ", " + cv.DecFmt + ", profilo " + cv.DecProfile + ", " + cv.DecBits + " bit) in AC-3 " + Ac3Option.Kbps + " kb/s con perdita; " + cv.OutputFrames + " frame" + (cv.DroppedHead > 0 ? ", " + cv.DroppedHead + " frame iniziale non scritto (precede l'inizio)" : "") + (cv.TailSamples > 0 ? ", ultimi " + cv.TailSamples + " campioni (< 32 ms) non convertiti" : "") + ".");
                }
                drain(true);
                foreach (TrackRun r in R.Tracks)
                {
                    if (r.BlScan != null) r.BlScan.Finish(((VideoPacketizer)r.Pk).TrailingEosOmitted);
                    if (r.ElScan != null) r.ElScan.Finish();
                    if (r.SrcVideo != null) r.SrcVideo.Finish();
                    if (r.SrcRaw != null) r.SrcRaw.Finish();
                }
                Tools.Phase(st, "Chiusura del file MKV");
                w.Finish(t.Duration > 0 ? Math.Round(t.Duration * 1000.0) : 0);
                R.Clusters = w.Clusters; R.Blocks = w.Blocks; R.OutputBytes = w.Length;
                R.Ok = R.Errors.Count == 0;
            }
            catch (OperationCancelled) { R.Cancelled = true; }
            catch (EncryptedSourceException ex) { R.Errors.Add(ex.Message); }
            catch (Exception ex) { R.Errors.Add("Errore del motore integrato: " + PathUtil.DescribeIo(ex)); }
            finally { if (w != null) w.Dispose(); if (R.Ac3 != null && R.Ac3.Conv != null) { R.Ac3.Conv.Dispose(); R.Ac3.Conv = null; } }
            return R;
        }

        public static long Ms(long t90) { return (long)Math.Round(t90 / 90.0, MidpointRounding.AwayFromZero); }

        static int StnWidth(TrackPlan t) { switch (t.StnFormat) { case 8: return 3840; case 4: case 6: return 1920; case 5: return 1280; case 2: case 7: return 720; case 1: case 3: return 720; } return 0; }
        static int StnHeight(TrackPlan t) { switch (t.StnFormat) { case 8: return 2160; case 4: case 6: return 1080; case 5: return 720; case 2: case 7: return 576; case 1: case 3: return 480; } return 0; }
    }
}

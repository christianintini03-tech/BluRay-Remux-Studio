// Suite di test della versione autonoma (BrsAutoTests.exe). Solo fixture sintetiche generate qui:
// nessun programma di terze parti, nessuna rete, PATH svuotato per l'intero processo di test.
// Uso: BrsAutoTests.exe [--only nome1,nome2] [--keep]
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Brs;

namespace BrsTest
{
    // ------------------------------------------------------------------ costruzione dei dischi di prova
    public class FxOptions
    {
        public string Kind = "p7";            // p7 (UHD DV FEL dual layer), p8, avc
        public bool Encrypted, DropVideoPacket, NoDovi, SkipLastEl, NoAud, ClpiWider, MultiAngle, Vc1, Lpcm51, TextSub, CoreOnlySecondClip;
        public int ExtraPgs;   // tracce PGS aggiuntive (PMT su piu' pacchetti TS)
        public int DupVideoPacket;  // +1 duplicato identico, -1 duplicato con payload diverso
        public int Frames = 48;
        public bool TwoClips = true;
        public bool ItaDts;                 // STN: DTS (0x1101) in italiano e TrueHD in inglese
        public List<byte[]> RealDts;        // frame DTS veri (codificati da FFmpeg nel test) al posto di quelli casuali
        public long AudioLead;              // AC-3 (avc), DTS (p7) o LPCM (p8): primi frame con PTS anteriore all'In_time della playlist (tick 90 kHz)
        public long PgsFirstTime = 45000, PgsSecondTime = 90000;   // tick 90 kHz rispetto all'In_time
        public bool SplitHevcPes, SplitHevcLate, TruncatedHevcTail, MissingHevcPts, TerminalEos;
        public bool FirstAudioNoPts;        // AC-3 (kind avc): primo PES audio senza PTS (caso non ancorabile)
    }

    public class FxExpect
    {
        public VideoExpect Video = new VideoExpect();
        public List<long> VideoMs = new List<long>();
        public Dictionary<string, MemoryStream> Raw = new Dictionary<string, MemoryStream>(); // codec id -> byte concatenati
        public List<long> ChaptersMs = new List<long>();
        public long DurationMs;
        public string Root = "";
        public void AddRaw(string key, byte[] d) { MemoryStream m; if (!Raw.TryGetValue(key, out m)) { m = new MemoryStream(); Raw[key] = m; } m.Write(d, 0, d.Length); }
    }

    public static class Fx
    {
        public const long Step = 3750;

        // Il generatore ordina per Dts, ma non scrive PTS/DTS nel PES di continuazione.
        // Lascia immutata la concatenazione dei payload, inclusi i prefissi Annex B.
        public static void SplitPes(EsTrack track, int index, params int[] cuts)
        {
            EsUnit first = track.Units[index];
            var split = new List<EsUnit>(); int from = 0;
            foreach (int end in cuts.Concat(new int[] { first.Data.Length }))
            {
                if (end <= from || end > first.Data.Length) throw new ArgumentOutOfRangeException("cuts");
                split.Add(new EsUnit { Data = first.Data.Skip(from).Take(end - from).ToArray(),
                    Pts = from == 0 ? first.Pts : -1, Dts = first.Dts < 0 ? first.Pts : first.Dts,
                    StreamId = first.StreamId, StreamIdExt = first.StreamIdExt });
                from = end;
            }
            track.Units.RemoveAt(index); track.Units.InsertRange(index, split);
        }

        static ClipSpec Clip(string name, long basePts, FxOptions o, FxExpect ex, Rnd r, long off90)
        {
            ClipSpec c = new ClipSpec { Name = name, Encrypted = o.Encrypted, ClpiWider = o.ClpiWider };
            long dur = o.Frames * Step;
            c.In45 = basePts / 2; c.Out45 = c.In45 + dur / 2;
            bool hevc = o.Kind != "avc";
            EsTrack bl = new EsTrack { Pid = 0x1011, StreamType = o.Vc1 ? 0xEA : (hevc ? 0x24 : 0x1B) };
            EsTrack el = null;
            if (o.Kind == "p7")
            {
                el = new EsTrack { Pid = 0x1015, StreamType = 0x24 };
                if (!o.NoDovi) el.Descriptors.Add(DiscW.DoviDescriptor(7, 6, 1, 1, 0, 6, 0x1011));
            }
            if (o.Kind == "p8" && !o.NoDovi) bl.Descriptors.Add(DiscW.DoviDescriptor(8, 6, 1, 0, 1, 1, 0));
            int before = ex.Video.PtsDecodeOrder.Count;
            Es.Video(new Es.VideoOptions { Hevc = hevc, Hdr10 = hevc, Hdr10Plus = o.Kind == "p7", RpuInBl = o.Kind == "p8", El = o.Kind == "p7", Aud = !o.NoAud, SkipLastEl = o.SkipLastEl, Frames = o.Frames, BasePts = basePts, Seed = r.Next(1, 100000) }, bl, el, ex.Video);
            for (int i = before; i < ex.Video.PtsDecodeOrder.Count; i++) ex.VideoMs.Add(Ms(ex.Video.PtsDecodeOrder[i] - basePts + off90));
            if (o.SplitHevcPes)
            {
                SplitPes(bl, 0, 2, 4, 5, 6, 8, 11);
                if (el != null) SplitPes(el, 0, 1, 3, 5, 9);
                // Un PES con il tempo della nuova AU puo' iniziare con gli ultimi byte dell'AU precedente.
                EsUnit next = bl.Units[bl.Units.Count - 1], prev = bl.Units[bl.Units.Count - 2];
                int middle = prev.Data.Length - 19;
                next.Data = prev.Data.Skip(middle).Concat(next.Data).ToArray();
                prev.Data = prev.Data.Take(middle).ToArray();
            }
            // Isola un frammento nella seconda clip: i probe della prima clip non lo incontrano.
            if (o.SplitHevcLate && name == "00002") SplitPes(el ?? bl, o.Frames - 3, 11);
            if (o.TerminalEos)
            {
                EsUnit last = bl.Units[bl.Units.Count - 1];
                last.Data = last.Data.Concat(new byte[] { 0, 0, 1, 0x48 }).ToArray();
            }
            if (o.TruncatedHevcTail)
            {
                EsTrack tail = el ?? bl;
                EsUnit last = tail.Units[tail.Units.Count - 1];
                last.Data = last.Data.Take(11).ToArray();  // AUD completo + start code + un solo byte HEVC a EOF reale
            }
            if (o.MissingHevcPts)
            {
                EsUnit lost = bl.Units[bl.Units.Count - 1];
                lost.Pts = -1; // Dts serve soltanto per ordinare il fixture: in un PES senza PTS non viene scritto
            }
            c.Tracks.Add(bl);
            if (el != null) c.Tracks.Add(el);
            if (o.DropVideoPacket) { c.DropPid = 0x1011; c.DropAfterPackets = 60; }
            if (o.DupVideoPacket != 0) { c.DupPid = 0x1011; c.DupIdentical = o.DupVideoPacket > 0; }

            if (o.Kind == "p7")
            {
                EsTrack thd = new EsTrack { Pid = 0x1100, StreamType = 0x83, DeclaredLength = true };
                int au = 0;
                for (long t = 0; t < dur; t += 8 * 75)
                {
                    MemoryStream m = new MemoryStream();
                    for (int i = 0; i < 8; i++) { byte[] a = Es.TrueHdAu(r, au % 64 == 0); m.Write(a, 0, a.Length); ex.AddRaw("thd", a); au++; }
                    thd.Units.Add(new EsUnit { Data = m.ToArray(), Pts = basePts + t, StreamIdExt = 0x72 });
                }
                if (!o.CoreOnlySecondClip || name == "00002")
                    for (long t = 0; t < dur; t += 2880)
                    {
                        byte[] f = Es.Ac3Frame(r); ex.AddRaw("thdcore", f);
                        thd.Units.Add(new EsUnit { Data = f, Pts = basePts + t, StreamIdExt = 0x76 });
                    }
                c.Tracks.Add(thd);
                EsTrack dts = new EsTrack { Pid = 0x1101, StreamType = 0x86, DeclaredLength = true };
                int di = 0;
                for (long t = -o.AudioLead; t < dur; t += 960) { byte[] f = o.RealDts != null ? o.RealDts[di++ % o.RealDts.Count] : Es.DtsFrame(r, true); ex.AddRaw("dts", f); dts.Units.Add(new EsUnit { Data = f, Pts = basePts + t, StreamId = 0xFD, StreamIdExt = 0x71 }); }
                c.Tracks.Add(dts);
            }
            else if (o.Kind == "p8")
            {
                EsTrack e3 = new EsTrack { Pid = 0x1100, StreamType = 0x84, DeclaredLength = true };
                for (long t = 0; t < dur; t += 2880)
                {
                    byte[] a = Es.Eac3Frame(r, false), b = Es.Eac3Frame(r, true);
                    ex.AddRaw("eac3", a); ex.AddRaw("eac3", b);
                    e3.Units.Add(new EsUnit { Data = a.Concat(b).ToArray(), Pts = basePts + t, StreamId = 0xFD, StreamIdExt = 0x72 });
                }
                c.Tracks.Add(e3);
                EsTrack pcm = new EsTrack { Pid = 0x1101, StreamType = 0x80, DeclaredLength = true };
                for (long t = -o.AudioLead; t < dur; t += 450)
                {
                    byte[] smp = r.Any(960);
                    byte asg = (byte)(o.Lpcm51 ? 0x91 : 0x31);
                    byte[] d = new byte[] { (byte)(smp.Length >> 8), (byte)smp.Length, asg, 0x40 }.Concat(smp).ToArray();
                    ex.AddRaw("pcm", smp);
                    pcm.Units.Add(new EsUnit { Data = d, Pts = basePts + t, StreamId = 0xBD });
                }
                c.Tracks.Add(pcm);
            }
            else
            {
                EsTrack a3 = new EsTrack { Pid = 0x1100, StreamType = 0x81, DeclaredLength = true };
                for (long t = -o.AudioLead; t < dur; t += 2880)
                {
                    byte[] f = Es.Ac3Frame(r); ex.AddRaw("ac3", f);
                    EsUnit u = new EsUnit { Data = f, Pts = basePts + t, StreamId = 0xBD };
                    if (o.FirstAudioNoPts && a3.Units.Count == 0) { u.Pts = -1; u.Dts = basePts + t; }  // Dts solo per l'ordine di multiplex: nel PES non viene scritto alcun tempo
                    a3.Units.Add(u);
                }
                c.Tracks.Add(a3);
            }
            EsTrack pg = new EsTrack { Pid = 0x1200, StreamType = o.TextSub ? 0x92 : 0x90, DeclaredLength = true };
            foreach (long[] ds in new long[][] { new long[] { o.PgsFirstTime, 1 }, new long[] { o.PgsSecondTime, 0 } })
            {
                List<byte[]> segs = Es.PgsDisplaySet(true, ds[1] == 1, r);
                foreach (byte[] s in segs) { ex.AddRaw("pgs", s); pg.Units.Add(new EsUnit { Data = s, Pts = basePts + ds[0], StreamId = 0xBD }); }
            }
            c.Tracks.Add(pg);
            for (int i = 1; i <= o.ExtraPgs; i++)
            {
                EsTrack x = new EsTrack { Pid = 0x1200 + i, StreamType = 0x90, DeclaredLength = true };
                x.Descriptors.Add(new byte[] { 0x05, 4, (byte)'H', (byte)'D', (byte)'M', (byte)'V' });
                foreach (byte[] s in Es.PgsDisplaySet(false, true, r)) { ex.AddRaw("pgs" + i, s); x.Units.Add(new EsUnit { Data = s, Pts = basePts + 30000 + i * 1000, StreamId = 0xBD }); }
                c.Tracks.Add(x);
            }
            return c;
        }

        public static long Ms(long t90) { return (long)Math.Round(t90 / 90.0, MidpointRounding.AwayFromZero); }

        public static StnSpec Stn(FxOptions o)
        {
            StnSpec s = new StnSpec();
            s.Video.Add(new int[] { 0x1011, o.Vc1 ? 0xEA : (o.Kind == "avc" ? 0x1B : 0x24), o.Kind == "avc" ? 6 : 8, 2, o.Kind == "avc" ? 0 : 1 });
            if (o.Kind == "p7") { s.Dv.Add(new int[] { 0x1015, 0x24 }); s.Audio.Add(new object[] { 0x1100, 0x83, o.ItaDts ? "eng" : "ita" }); s.Audio.Add(new object[] { 0x1101, 0x86, o.ItaDts ? "ita" : "eng" }); }
            else if (o.Kind == "p8") { s.Audio.Add(new object[] { 0x1100, 0x84, "ita" }); s.Audio.Add(new object[] { 0x1101, 0x80, "eng" }); }
            else s.Audio.Add(new object[] { 0x1100, 0x81, "ita" });
            s.Pg.Add(new object[] { 0x1200, o.TextSub ? 0x92 : 0x90, "ita" });
            string[] langs = { "eng", "fra", "deu", "spa", "por", "nld", "dan", "fin" };
            for (int i = 1; i <= o.ExtraPgs; i++) s.Pg.Add(new object[] { 0x1200 + i, 0x90, langs[i % langs.Length] });
            return s;
        }

        // Disco con: 00001 (film, 2 clip, capitoli), 00004 (stesse clip in ordine inverso: ambigua), 00003 (extra breve).
        public static FxExpect Disc(string root, FxOptions o, bool extras = true)
        {
            FxExpect ex = new FxExpect { Root = root };
            Rnd r = new Rnd(4242);
            long dur = o.Frames * Step;
            ClipSpec c1 = Clip("00001", 900000, o, ex, r, 0);
            List<ClipSpec> clips = new List<ClipSpec> { c1 };
            if (o.TwoClips) clips.Add(Clip("00002", 5400000, o, ex, r, dur));
            PlaylistSpec main = new PlaylistSpec { Name = "00001", Clips = clips, Stn = Stn(o), MultiAngle = o.MultiAngle };
            main.Marks.Add(new long[] { 0, c1.In45 }); main.Marks.Add(new long[] { 0, c1.In45 + 45000 });
            ex.ChaptersMs.Add(0); ex.ChaptersMs.Add(1000);
            if (o.TwoClips) { main.Marks.Add(new long[] { 1, clips[1].In45 + 22500 }); ex.ChaptersMs.Add(Ms(dur) + 500); }
            ex.DurationMs = Ms(dur * clips.Count);
            List<PlaylistSpec> pls = new List<PlaylistSpec> { main };
            if (extras && o.TwoClips)
            {
                pls.Add(new PlaylistSpec { Name = "00004", Clips = new List<ClipSpec> { clips[1], clips[0] }, Stn = Stn(o) });
                FxOptions eo = new FxOptions { Kind = o.Kind, Frames = 24, Encrypted = o.Encrypted, TwoClips = false };
                FxExpect dummy = new FxExpect();
                ClipSpec c3 = Clip("00003", 9000000, eo, dummy, new Rnd(7), 0);
                pls.Add(new PlaylistSpec { Name = "00003", Clips = new List<ClipSpec> { c3 }, Stn = Stn(eo) });
            }
            DiscW.WriteDisc(root, pls);
            return ex;
        }
    }

    // ------------------------------------------------------------------ lettura indipendente del risultato (lato test)
    public class OutTrack { public MkvTrackInfo Info; public List<long> Ms = new List<long>(); public MemoryStream Raw = new MemoryStream(); public List<byte[]> Bl = new List<byte[]>(), El = new List<byte[]>(), Rpu = new List<byte[]>(); public int Keys; }

    public static class OutRead
    {
        public static Dictionary<int, OutTrack> Read(string path, out MkvFile f)
        {
            Dictionary<int, OutTrack> d = new Dictionary<int, OutTrack>();
            MkvReader rd = new MkvReader(path, null);
            rd.OnBlock = (track, ms, key, buf, off, len) =>
            {
                OutTrack t; if (!d.TryGetValue(track, out t)) { t = new OutTrack(); d[track] = t; }
                t.Ms.Add(ms); if (key) t.Keys++;
                t.Raw.Write(buf, off, len);
            };
            f = rd.Read();
            foreach (KeyValuePair<int, OutTrack> kv in d)
            {
                kv.Value.Info = f.Track(kv.Key);
                if (kv.Value.Info != null && kv.Value.Info.CodecId == MkvIds.Hevc) SplitHevc(kv.Value);
            }
            return d;
        }

        // Terza implementazione, solo per i test: i blocchi sono riletti dal buffer concatenato usando i tempi come separatori non servono:
        // ogni blocco e' una sequenza di NAL con lunghezza a 4 byte, quindi basta scorrere il flusso concatenato.
        static void SplitHevc(OutTrack t)
        {
            byte[] b = t.Raw.ToArray();
            int p = 0;
            while (p + 4 <= b.Length)
            {
                int n = (b[p] << 24) | (b[p + 1] << 16) | (b[p + 2] << 8) | b[p + 3];
                p += 4;
                byte[] nal = new byte[n]; Buffer.BlockCopy(b, p, nal, 0, n); p += n;
                int ty = (nal[0] >> 1) & 0x3F;
                if (ty == 35 || ty == 38) continue;
                if (ty == 63) { byte[] inner = nal.Skip(2).ToArray(); int it = (inner[0] >> 1) & 0x3F; if (it != 35 && it != 38) t.El.Add(inner); }
                else if (ty == 62) t.Rpu.Add(nal);
                else t.Bl.Add(nal);
            }
        }
    }

    // ------------------------------------------------------------------ runner
    public static partial class Program
    {
        static string Work, RunDir, SrcDir, BuildDir;
        static int Pass, Fail, Skipped;
        class TestSkipped : Exception { public TestSkipped(string m) : base(m) { } }
        static void Skip(string why) { throw new TestSkipped(why); }
        static readonly List<Dictionary<string, object>> Results = new List<Dictionary<string, object>>();

        class TestFailed : Exception { public TestFailed(string m) : base(m) { } }
        static void Ok(bool cond, string what) { if (!cond) throw new TestFailed(what); }
        static void Eq<T>(T exp, T act, string what) { if (!object.Equals(exp, act)) throw new TestFailed(what + ": atteso '" + exp + "', trovato '" + act + "'"); }

        static Settings NewSettings(string dir)
        {
            Settings s = new Settings();
            s.ReportsDir = Path.Combine(dir, "reports");
            s.ExtraMaxMinutes = 0.03;     // 1,8 s: le fixture da 1 s sono "extra", quelle da 4 s no
            s.SpaceMarginBytes = 1 << 20;
            return s;
        }

        static string Dir(string name) { string d = Path.Combine(RunDir, name); Directory.CreateDirectory(d); return d; }

        static Title FindTitle(AnalysisResult a, string name)
        {
            foreach (SourceInfo s in a.Sources) foreach (Title t in s.Titles) if (t.Name == name) return t;
            throw new TestFailed("titolo " + name + " non trovato");
        }

        static Dictionary<string, string> Snapshot(string root)
        {
            Dictionary<string, string> r = new Dictionary<string, string>();
            using (SHA256 sha = SHA256.Create())
                foreach (string f in Directory.GetFiles(root, "*", SearchOption.AllDirectories))
                {
                    FileInfo fi = new FileInfo(f);
                    r[f] = Hex.Of(sha.ComputeHash(File.ReadAllBytes(f))) + "|" + fi.Length + "|" + fi.LastWriteTimeUtc.Ticks;
                }
            return r;
        }

        static string Sha(byte[] d) { using (SHA256 s = SHA256.Create()) return Hex.Of(s.ComputeHash(d)); }

        static JobResult RunJob(Settings s, Title t, string dest, CancelFlag c = null, long freeOverride = 1L << 40)
        {
            JobRequest req = Jobs.NewRequest(t, dest, "", true, true);
            return Jobs.Run(s, req, c ?? new CancelFlag(), new JobState(), freeOverride);
        }

        static string Reasons(JobResult r) { return r.Status + ": " + string.Join(" | ", r.Reasons.Take(6).ToArray()); }

        static void NoOutput(string dest)
        {
            Ok(Directory.GetFiles(dest, "*.mkv").Length == 0, "nessun MKV deve essere pubblicato");
            Ok(Directory.GetDirectories(dest, ".brs-tmp-*").Length == 0, "il temporaneo deve essere rimosso");
        }

        // Remux completo + controlli lato test contro i valori generati.
        static JobResult FullRemux(FxOptions o, string name, Action<FxExpect, Dictionary<int, OutTrack>, MkvFile, JobResult> extra)
        {
            string d = Dir(name), root = Path.Combine(d, "Disco Prova àè"), dest = Path.Combine(d, "uscita");
            Directory.CreateDirectory(dest);
            FxExpect ex = Fx.Disc(root, o);
            Dictionary<string, string> before = Snapshot(root);
            Settings s = NewSettings(d);
            AnalysisResult a = Analyzer.Analyze(s, root, new CancelFlag(), new JobState());
            Title t = FindTitle(a, "00001.mpls");
            Ok(t.Blockers.Count == 0, "il titolo non deve essere bloccato: " + string.Join(" | ", t.Blockers.ToArray()));
            JobResult r = RunJob(s, t, dest);
            Ok(r.Status == "Verificato", "esito atteso Verificato, ottenuto " + Reasons(r) + " " + string.Join(" | ", r.Checks.Where(k => k.Status != CheckStatus.OK).Select(k => k.Area + "/" + k.Item + " " + k.Expected + " vs " + k.Actual).ToArray()));
            Ok(r.Published && File.Exists(r.FinalPath), "file pubblicato");
            Ok(r.Checks.Count > 20 && r.Checks.All(k => k.Status == CheckStatus.OK), "tutti i controlli OK");
            Ok(File.Exists(r.ReportTxt) && File.Exists(r.ReportJson), "report scritti");
            Dictionary<string, string> after = Snapshot(root);
            Ok(before.Count == after.Count && before.All(kv => after.ContainsKey(kv.Key) && after[kv.Key] == kv.Value), "la sorgente deve restare identica (hash, dimensione, data)");
            Ok(Directory.GetDirectories(dest, ".brs-tmp-*").Length == 0, "temporaneo rimosso");
            MkvFile f;
            Dictionary<int, OutTrack> ot = OutRead.Read(r.FinalPath, out f);
            Eq(r.OutputSha256, Sha(File.ReadAllBytes(r.FinalPath)), "SHA-256 riportato = SHA-256 del file pubblicato");
            OutTrack v = ot[1];
            Eq(ex.ChaptersMs.Count, f.ChaptersMs.Count, "numero capitoli");
            for (int i = 0; i < ex.ChaptersMs.Count; i++) Eq(ex.ChaptersMs[i], f.ChaptersMs[i], "capitolo " + (i + 1));
            Eq((double)ex.DurationMs, f.DurationMs, "durata");
            Eq(string.Join(",", ex.VideoMs.Select(x => x.ToString()).ToArray()), string.Join(",", v.Ms.Select(x => x.ToString()).ToArray()), "timestamp video (dai PTS generati)");
            Eq(ex.Video.Irap, (long)v.Keys, "keyframe = IRAP generati");
            extra(ex, ot, f, r);
            return r;
        }

        static void CheckVideoHashes(FxExpect ex, OutTrack v)
        {
            Eq(VideoExpect.Hash(ex.Video.Bl), VideoExpect.Hash(v.Bl), "NAL base layer (hash dai NAL generati)");
            Eq(VideoExpect.Hash(ex.Video.El), VideoExpect.Hash(v.El), "NAL enhancement layer");
            Eq(VideoExpect.Hash(ex.Video.Rpu), VideoExpect.Hash(v.Rpu), "RPU");
            Eq(ex.Video.Rpu.Count, v.Rpu.Count, "numero RPU");
        }

        static void CheckRaw(FxExpect ex, Dictionary<int, OutTrack> ot, int track, string key, string codec)
        {
            Eq(codec, ot[track].Info.CodecId, "codec traccia " + track);
            Eq(Sha(ex.Raw[key].ToArray()), Sha(ot[track].Raw.ToArray()), "byte audio/sottotitoli traccia " + track + " (" + key + ")");
        }

        // -------------------------------------------------------------- test
        static void T_UhdP7(string name)
        {
            FullRemux(new FxOptions { Kind = "p7" }, name, (ex, ot, f, r) =>
            {
                Eq(5, f.Tracks.Count, "tracce: video, TrueHD, core AC-3, DTS-HD, PGS");
                OutTrack v = ot[1];
                CheckVideoHashes(ex, v);
                Ok(ex.Video.H10p.Count > 0, "fixture con HDR10+");
                MkvTrackInfo vi = v.Info;
                Eq(MkvIds.Hevc, vi.CodecId, "codec video");
                Eq(3840, vi.Width, "larghezza da SPS"); Eq(2160, vi.Height, "altezza da SPS");
                Eq(16, vi.Transfer, "trasferimento PQ (16) da VUI"); Eq(9, vi.Primaries, "primarie BT.2020"); Eq(9, vi.Matrix, "matrice BT.2020nc");
                Eq(1000, vi.MaxCll, "MaxCLL"); Eq(400, vi.MaxFall, "MaxFALL");
                Ok(vi.Mastering != null && Math.Abs(vi.Mastering[8] - 1000) < 1e-6 && Math.Abs(vi.Mastering[9] - 0.005) < 1e-9 && Math.Abs(vi.Mastering[0] - 0.68) < 1e-9, "MasteringMetadata (R x 0.68, Lmax 1000, Lmin 0.005)");
                Eq(MkvIds.DvcC, vi.DoviType, "tipo mapping DV (dvcC per profilo 7)");
                byte[] rec = vi.DoviRecord;
                Ok(rec != null && rec.Length == 24, "record DV di 24 byte");
                int pv = (rec[2] << 8) | rec[3];
                Eq(7, pv >> 9, "DV profilo"); Eq(6, (pv >> 3) & 0x3F, "DV livello"); Eq(1, (pv >> 2) & 1, "DV RPU"); Eq(1, (pv >> 1) & 1, "DV EL"); Eq(1, pv & 1, "DV BL"); Eq(6, rec[4] >> 4, "DV compatibilita'");
                List<byte[]> ps = Verify.ParamSets(vi.CodecPrivate, true);
                Ok(ps != null && ps.Any(x => x.SequenceEqual(ex.Video.Sps)) && ps.Any(x => x.SequenceEqual(ex.Video.Vps)) && ps.Any(x => x.SequenceEqual(ex.Video.Pps)), "hvcC con VPS/SPS/PPS generati");
                Eq(2, (int)vi.CodecPrivate[1] & 0x1F, "hvcC profile_idc Main10");
                Eq(4, ps.Count, "hvcC con VPS + SPS + due PPS distinti");
                CheckRaw(ex, ot, 2, "thd", MkvIds.TrueHd);
                CheckRaw(ex, ot, 3, "thdcore", MkvIds.Ac3);
                CheckRaw(ex, ot, 4, "dts", MkvIds.Dts);
                CheckRaw(ex, ot, 5, "pgs", MkvIds.Pgs);
                Eq(8, ot[2].Info.Channels, "canali TrueHD da major sync"); Eq(48000.0, ot[2].Info.SampleRate, "frequenza TrueHD");
                Eq(6, ot[4].Info.Channels, "canali core DTS (5.1)");
                Eq("ita", ot[2].Info.Lang, "lingua TrueHD"); Eq("eng", ot[4].Info.Lang, "lingua DTS");
                Ok(ot[2].Info.Default && !ot[4].Info.Default && !ot[3].Info.Default && !ot[5].Info.Default, "flag default: solo video e primo audio");
                Eq(2400 * 2, ot[2].Ms.Count, "una access unit TrueHD per blocco");
                Ok(r.Checks.Any(k => k.Item.StartsWith("HDR10+") && k.Status == CheckStatus.OK), "controllo HDR10+ presente e OK");
                Ok(r.Checks.Any(k => k.Item.StartsWith("Configurazione Dolby Vision") && k.Status == CheckStatus.OK), "controllo configurazione DV presente e OK");
            });
        }

        static void T_HevcSplitPes(string name)
        {
            FullRemux(new FxOptions { Kind = "p7", SplitHevcPes = true }, name + "-p7", (ex, ot, f, r) =>
            {
                CheckVideoHashes(ex, ot[1]);
                CheckRaw(ex, ot, 2, "thd", MkvIds.TrueHd);
                CheckRaw(ex, ot, 3, "thdcore", MkvIds.Ac3);
                CheckRaw(ex, ot, 4, "dts", MkvIds.Dts);
                CheckRaw(ex, ot, 5, "pgs", MkvIds.Pgs);
                Ok(r.Checks.Any(k => k.Item.StartsWith("HDR10+") && k.Status == CheckStatus.OK), "HDR10+ verificato");
                Ok(r.Checks.Any(k => k.Item.StartsWith("Configurazione Dolby Vision") && k.Status == CheckStatus.OK), "DV a due strati verificato");
            });
            FullRemux(new FxOptions { Kind = "p8", SplitHevcPes = true }, name + "-p8", (ex, ot, f, r) =>
            {
                CheckVideoHashes(ex, ot[1]);
                CheckRaw(ex, ot, 2, "eac3", MkvIds.Eac3);
                CheckRaw(ex, ot, 3, "pcm", MkvIds.PcmBig);
                CheckRaw(ex, ot, 4, "pgs", MkvIds.Pgs);
                Eq(MkvIds.DvvC, ot[1].Info.DoviType, "il profilo Dolby Vision a strato singolo resta segnalato");
            });
            JellyfinTest(name + "-jellyfin", true);
        }

        static void T_HevcLateSplit(string name)
        {
            FullRemux(new FxOptions { Kind = "p7", SplitHevcLate = true }, name, (ex, ot, f, r) =>
            {
                CheckVideoHashes(ex, ot[1]);
                Ok(r.Checks.Any(k => k.Item.StartsWith("Configurazione Dolby Vision") && k.Status == CheckStatus.OK), "layer EL della seconda clip accoppiato completo");
                CheckRaw(ex, ot, 2, "thd", MkvIds.TrueHd);
                CheckRaw(ex, ot, 3, "thdcore", MkvIds.Ac3);
                CheckRaw(ex, ot, 4, "dts", MkvIds.Dts);
                CheckRaw(ex, ot, 5, "pgs", MkvIds.Pgs);
            });
        }

        static void T_HevcTerminalEos(string name)
        {
            FullRemux(new FxOptions { Kind = "p8", TerminalEos = true, TwoClips = false }, name, (ex, ot, f, r) =>
            {
                CheckVideoHashes(ex, ot[1]);
                Ok(r.Checks.Any(k => k.Item == "Marcatore HEVC di fine sequenza" && k.Status == CheckStatus.OK), "il report dichiara il solo marcatore omesso");
            });
            Blocked(name + "-prima-di-altra-clip", new FxOptions { Kind = "p8", TerminalEos = true, TwoClips = true }, "NAL troncato (BL)", false);
        }

        static void T_HevcRealTruncation(string name)
        {
            Blocked(name + "-bl", new FxOptions { Kind = "p8", TruncatedHevcTail = true, TwoClips = false }, "NAL troncato (BL)", false);
            Blocked(name + "-el", new FxOptions { Kind = "p7", TruncatedHevcTail = true }, "NAL troncato (EL)", false);
        }

        static void T_HevcSplitTiming(string name)
        {
            // Il PES successivo continua un AUD con PTS ancorato al prefisso nel PES precedente.
            // Non puo' riassegnare allo stesso timestamp due access unit successive.
            var p = new VideoPacketizer(new TrackPlan { Kind = "video", Pid = 0x1011, Coding = 0x24 }, true, false);
            var frames = new List<MuxFrame>(); p.Emit = frames.Add;
            byte[] aud = { 0, 0, 0, 1, 0x46, 1, 0x50 };
            byte[] slice = { 0, 0, 1, 0x26, 1, 0x80 };
            Action<byte[], long, long, bool> send = (data, pts, dts, has) => p.Push(new Pes
            {
                Data = data, Length = data.Length, HasPts = has, Pts = pts, HasDts = has, Dts = dts
            });
            send(aud.Take(5).ToArray(), 0, -1, true);
            send(aud.Skip(5).Concat(slice).ToArray(), -1, -1, false);
            send(aud.Concat(slice).ToArray(), 7500, 3750, true);
            p.EndClip();
            Ok(!p.Fatal, "stream a cavallo dei PES integro");
            Eq(2, frames.Count, "due frame emessi in ordine di decodifica");
            Eq(0L, frames[0].Pts, "PTS ancorato al PES col prefisso");
            Eq(-1L, frames[0].Dts, "DTS -1 valido (non un valore assente)");
            Eq(7500L, frames[1].Pts, "PTS successivo");
            Eq(3750L, frames[1].Dts, "DTS successivo distinto dal PTS");
            Blocked(name + "-pts-assente", new FxOptions { Kind = "p8", MissingHevcPts = true, TwoClips = false }, "access unit senza PTS univoco", false);
        }

        static void T_HevcProbeWindow(string name)
        {
            string d = Dir(name), path = Path.Combine(d, "probe.m2ts");
            var es = new EsTrack { Pid = 0x1011, StreamType = 0x24 };
            Es.Video(new Es.VideoOptions { Frames = 5 }, es, null, new VideoExpect());
            // Il secondo PES ha in coda un header video di un solo byte, il successivo lo completa.
            // Prima del fix il probe consegnava la coda del PES al packetizer come se fosse EOF.
            Fx.SplitPes(es, 1, 11);
            var spec = new ClipSpec(); spec.Tracks.Add(es); DiscW.WriteM2ts(path, spec);
            var t = new Title();
            t.Clips.Add(new ClipRef { Path = path, Name = "probe", Size = new FileInfo(path).Length });
            t.Tracks.Add(new TrackPlan { Kind = "video", Pid = es.Pid, Coding = 0x24 });
            var pr = Remux.Probe(t, t.Clips[0].Size + 192, new CancelFlag());
            Ok(pr.Ok && pr.Stats[es.Pid].Pes < es.Units.Count, "probe breve OK senza consumare una coda incompleta: " + string.Join(" | ", pr.Problems.ToArray()));
            var full = Remux.Probe(t, t.Clips[0].Size + 192, new CancelFlag(), true);
            Ok(full.Ok && full.Stats[es.Pid].Pes == es.Units.Count, "EOF reale: tutti i PES letti e verificati");
            Eq(5L, full.Packetizers.Values.Single().Frames, "nessun frame perso leggendo fino all'EOF");
        }

        static void T_HevcSplitExcerptRejected(string name)
        {
            string d = Dir(name), root = Path.Combine(d, "disco");
            Fx.Disc(root, new FxOptions { Kind = "p8", SplitHevcPes = true, Frames = 96, TwoClips = false }, false);
            Title t = FindTitle(Analyzer.Analyze(NewSettings(d), root, new CancelFlag(), new JobState()), "00001.mpls");
            var ex = Remux.PlanExcerpt(t, 0.0, 1.0, new CancelFlag());
            Ok(ex.Error.Length > 0, "il vecchio taglio per PES non deve dichiarare valido un estratto frammentato");
        }

        static void T_P8Eac3Lpcm(string name)
        {
            FullRemux(new FxOptions { Kind = "p8" }, name, (ex, ot, f, r) =>
            {
                Eq(4, f.Tracks.Count, "tracce: video, E-AC-3, LPCM, PGS");
                CheckVideoHashes(ex, ot[1]);
                Eq(MkvIds.DvvC, ot[1].Info.DoviType, "tipo mapping DV (dvvC per profilo 8)");
                int pv = (ot[1].Info.DoviRecord[2] << 8) | ot[1].Info.DoviRecord[3];
                Eq(8, pv >> 9, "DV profilo 8"); Eq(0, (pv >> 1) & 1, "DV EL assente"); Eq(1, ot[1].Info.DoviRecord[4] >> 4, "compatibilita' 1");
                CheckRaw(ex, ot, 2, "eac3", MkvIds.Eac3);
                Eq(ot[2].Ms.Count * 2, (int)(ex.Raw["eac3"].Length / 768), "blocco E-AC-3 = frame indipendente + dipendente");
                CheckRaw(ex, ot, 3, "pcm", MkvIds.PcmBig);
                Eq(16, ot[3].Info.BitDepth, "LPCM 16 bit"); Eq(2, ot[3].Info.Channels, "LPCM stereo");
                CheckRaw(ex, ot, 4, "pgs", MkvIds.Pgs);
            });
        }

        // Timestamp assoluti presenti nel PES, negativi solo una volta rimappati all'In_time.
        static void T_TimedBeforeIn(string name)
        {
            FullRemux(new FxOptions { Kind = "p8", AudioLead = 360, PgsFirstTime = -180, TwoClips = false }, name, (ex, ot, f, r) =>
            {
                CheckVideoHashes(ex, ot[1]);
                CheckRaw(ex, ot, 2, "eac3", MkvIds.Eac3);
                CheckRaw(ex, ot, 3, "pcm", MkvIds.PcmBig);
                CheckRaw(ex, ot, 4, "pgs", MkvIds.Pgs);
                Eq((int)(ex.Raw["pcm"].Length / 960), ot[3].Ms.Count, "nessun blocco LPCM perso");
                for (int i = 0; i < ot[3].Ms.Count; i++)
                    Eq(-4L + 5L * i, ot[3].Ms[i], "timestamp LPCM " + i);
                Ok(ot[4].Ms.SequenceEqual(new long[] { -2, 1000 }), "entrambi i display set PGS conservano il tempo");
            });
        }

        // Il valore numerico non sostituisce il flag di presenza del timestamp.
        static void T_TimedMissingPts(string name)
        {
            var pcm = new LpcmPacketizer(new TrackPlan { Coding = 0x80, Kind = "audio", Pid = 0x1101 });
            var pgs = new PgsPacketizer(new TrackPlan { Coding = 0x90, Kind = "subtitle", Pid = 0x1200 });
            byte[] audio = new byte[] { 0, 4, 0x31, 0x40, 0, 0, 0, 0 };
            byte[] pcs = Es.PgsDisplaySet(true, false, new Rnd(1))[0];
            pcm.Push(new Pes { Data = audio, Length = audio.Length, HasPts = false });
            pgs.Push(new Pes { Data = pcs, Length = pcs.Length, HasPts = false });
            Ok(pcm.Fatal && pcm.Errors.Any(x => x.Contains("senza PTS")), "LPCM senza timestamp rifiutato");
            Ok(pgs.Fatal && pgs.Errors.Any(x => x.Contains("senza PTS")), "PCS senza timestamp rifiutato");
        }

        static void T_TimedBeforeWindow(string name)
        {
            // Fuori intervallo: non scartare silenziosamente questi dati per pubblicare un archivio.
            Blocked(name + "-pcm", new FxOptions { Kind = "p8", AudioLead = 900, TwoClips = false }, "LPCM interamente prima", false);
            Blocked(name + "-pgs", new FxOptions { Kind = "p8", PgsFirstTime = -450000, PgsSecondTime = -900, TwoClips = false }, "PGS interamente prima", false);
        }

        static void T_TimedExcerpt(string name)
        {
            string d = Dir(name), root = Path.Combine(d, "disco");
            FxExpect ex = Fx.Disc(root, new FxOptions { Kind = "p8", Frames = 96, TwoClips = false, AudioLead = 360, PgsFirstTime = -180 }, false);
            Title t = FindTitle(Analyzer.Analyze(NewSettings(d), root, new CancelFlag(), new JobState()), "00001.mpls");
            var pr = Remux.Probe(t, Remux.ProbeBytesJob, new CancelFlag()); Analyzer.ApplyScan(t, pr);
            var plan = Remux.PlanExcerpt(t, 0.9, 1.0, new CancelFlag()); Eq("", plan.Error, "pianificazione");
            Eq(90000L, plan.StartPts, "inizio a 1 s"); Eq(90000L, plan.CutPts, "durata estratto 1 s");
            Title clip = Remux.ExcerptTitle(t, plan); string path = Path.Combine(d, "estratto.mkv");
            var rr = Remux.Run(clip, pr, path, new CancelFlag(), new JobState(), plan);
            Ok(rr.Ok, "remux estratto: " + string.Join(" | ", rr.Errors.ToArray()));
            MkvFile f; var ot = OutRead.Read(path, out f);
            // Il PES LPCM a 1001 ms e' il primo dopo il taglio: gli oltre 1.000 ms precedenti non vanno emessi.
            Ok(ot[3].Ms.SequenceEqual(Enumerable.Range(0, 200).Select(i => (long)(1 + 5 * i))), "solo LPCM tra inizio e fine");
            Ok(ot[3].Raw.ToArray().SequenceEqual(ex.Raw["pcm"].ToArray().Skip(201 * 960).Take(200 * 960)), "solo campioni originali nell'intervallo");
            Ok(ot[4].Ms.SequenceEqual(new long[] { 0 }), "solo il secondo display set PGS, esattamente sul taglio");
        }

        static void T_Avc(string name)
        {
            FullRemux(new FxOptions { Kind = "avc" }, name, (ex, ot, f, r) =>
            {
                Eq(3, f.Tracks.Count, "tracce: video AVC, AC-3, PGS");
                Eq(MkvIds.Avc, ot[1].Info.CodecId, "codec AVC");
                Eq(1920, ot[1].Info.Width, "larghezza da STN (1080p)");
                List<byte[]> ps = Verify.ParamSets(ot[1].Info.CodecPrivate, false);
                Ok(ps != null && ps.Any(x => x.SequenceEqual(ex.Video.Sps)), "avcC con SPS generato");
                CheckRaw(ex, ot, 2, "ac3", MkvIds.Ac3);
                Eq(6, ot[2].Info.Channels, "AC-3 5.1");
                CheckRaw(ex, ot, 3, "pgs", MkvIds.Pgs);
                Ok(ot[1].Info.DoviRecord == null, "nessun mapping DV per AVC");
            });
        }

        // Regressione F1 (00800 / 00075.m2ts): PES AC-3 con PTS presente ma anteriore all'In_time della playlist.
        // Prima della correzione il PTS rimappato (negativo) era scambiato per "PTS assente" -> "primo frame audio senza PTS".
        // Il frame resta con il suo tempo reale (negativo, ancorato al PTS del PES) e nessun byte viene perso o alterato.
        static void T_AudioBeforeIn(string name)
        {
            // 4 ms (frame a cavallo dell'In_time), 36 ms (primo frame tutto prima), 18,71 ms e 0,5 ms (anticipi non interi in ms, come F1)
            foreach (long lead in new long[] { 360, 3240, 1684, 45 })
            {
                long lead1 = lead;
                FullRemux(new FxOptions { Kind = "avc", AudioLead = lead1, TwoClips = false }, name + "-" + (lead1 / 90) + "ms", (ex, ot, f, r) =>
                {
                    Eq(3, f.Tracks.Count, "tracce: video AVC, AC-3, PGS");
                    CheckRaw(ex, ot, 2, "ac3", MkvIds.Ac3);
                    long frames = ex.Raw["ac3"].Length / Es.Ac3Frame(new Rnd(1)).Length;
                    Eq(frames, (long)ot[2].Ms.Count, "un blocco per ogni frame AC-3 generato (nessun frame perso)");
                    Eq(Fx.Ms(-lead1), ot[2].Ms[0], "primo blocco AC-3 al suo PTS reale rispetto all'In_time (arrotondato come la sorgente)");
                    for (int i = 1; i < ot[2].Ms.Count; i++) Ok(Math.Abs(ot[2].Ms[i] - ot[2].Ms[i - 1] - 32) <= 1, "passo dei blocchi AC-3 (" + i + "; " + string.Join(",", ot[2].Ms.Skip(Math.Max(0, i - 3)).Take(6).Select(x => x.ToString()).ToArray()) + "; " + ot[2].Ms.Count + " blocchi)");
                    Eq(0L, ot[1].Ms.Min(), "il video parte comunque dall'In_time");
                    CheckRaw(ex, ot, 3, "pgs", MkvIds.Pgs);
                    Ok(r.Checks.Any(k => k.Item == "Primo timestamp" && k.Expected == Fx.Ms(-lead1) + " ms" && k.Status == CheckStatus.OK), "la verifica confronta il primo timestamp negativo con la sorgente");
                });
            }
            // UHD Dolby Vision dual layer (BL+EL, HDR10, HDR10+), due clip, DTS in anticipo di 4 ms: tutto il resto invariato
            FullRemux(new FxOptions { Kind = "p7", AudioLead = 360 }, name + "-p7", (ex, ot, f, r) =>
            {
                Eq(5, f.Tracks.Count, "tracce: video, TrueHD, core AC-3, DTS-HD, PGS");
                CheckVideoHashes(ex, ot[1]);
                Eq(MkvIds.DvcC, ot[1].Info.DoviType, "mapping DV profilo 7");
                Eq(16, ot[1].Info.Transfer, "HDR PQ");
                CheckRaw(ex, ot, 2, "thd", MkvIds.TrueHd);
                CheckRaw(ex, ot, 3, "thdcore", MkvIds.Ac3);
                CheckRaw(ex, ot, 4, "dts", MkvIds.Dts);
                CheckRaw(ex, ot, 5, "pgs", MkvIds.Pgs);
                Eq(-4L, ot[4].Ms[0], "primo blocco DTS al suo PTS reale (-4 ms)");
                Ok(r.Checks.Any(k => k.Item.StartsWith("HDR10+") && k.Status == CheckStatus.OK), "HDR10+ verificato");
            });
        }

        // Caso non risolvibile: il primo PES AC-3 della clip non ha PTS. Nessun tempo viene inventato:
        // il remux si ferma con il motivo e non pubblica nulla.
        static void T_AudioNoPtsStart(string name)
        {
            string d = Dir(name), root = Path.Combine(d, "disco"), dest = Path.Combine(d, "uscita");
            Directory.CreateDirectory(dest);
            Fx.Disc(root, new FxOptions { Kind = "avc", FirstAudioNoPts = true, TwoClips = false }, false);
            Dictionary<string, string> before = Snapshot(root);
            Settings s = NewSettings(d);
            Title t = FindTitle(Analyzer.Analyze(s, root, new CancelFlag(), new JobState()), "00001.mpls");
            JobResult r = RunJob(s, t, dest);
            Ok(r.Status != "Verificato" && !r.Published, "nessun esito Verificato: " + Reasons(r));
            Ok(r.Reasons.Any(x => x.Contains("primo frame audio senza PTS") && x.Contains("0x1100")), "motivo esplicito sul PID AC-3: " + Reasons(r));
            NoOutput(dest);
            Dictionary<string, string> after = Snapshot(root);
            Ok(before.Count == after.Count && before.All(kv => after.ContainsKey(kv.Key) && after[kv.Key] == kv.Value), "sorgente intatta");
        }

        // Estratto iniziale (come quello di collaudo per F1): l'audio prima dell'In_time entra come nel remux completo.
        static void T_ExcerptAudioBeforeIn(string name)
        {
            string d = Dir(name), root = Path.Combine(d, "disco"), dest = Path.Combine(d, "uscita");
            Directory.CreateDirectory(dest);
            FxExpect ex = Fx.Disc(root, new FxOptions { Kind = "p7", AudioLead = 360, TwoClips = false }, false);
            Settings s = NewSettings(d);
            Title t = FindTitle(Analyzer.Analyze(s, root, new CancelFlag(), new JobState()), "00001.mpls");
            ProbeResult pr = Remux.Probe(t, Remux.ProbeBytesJob, new CancelFlag());
            Analyzer.ApplyScan(t, pr);
            Remux.ExcerptPlan plan = Remux.PlanExcerpt(t, 0.5, new CancelFlag());
            Eq("", plan.Error, "pianificazione dell'estratto");
            Title et = Remux.ExcerptTitle(t, plan);
            string outFile = Path.Combine(dest, "estratto.mkv");
            RemuxResult rr = Remux.Run(et, pr, outFile, new CancelFlag(), new JobState(), plan);
            Ok(rr.Ok, "remux dell'estratto: " + string.Join(" | ", rr.Errors.ToArray()));
            Dictionary<int, OutputTrackDigest> od = new Dictionary<int, OutputTrackDigest>();
            MkvFile mf = Verify.ReadOutput(outFile, od, rr.Tracks.Where(x => x.IsVideo).ToDictionary(x => x.Number, x => x.Hevc), new CancelFlag(), new JobState(), rr.OutputBytes);
            List<Check> checks = Verify.Compare(et, rr, mf, od);
            Eq("Verificato", Verify.Overall(checks), "estratto verificato: " + string.Join(" | ", checks.Where(k => k.Status != CheckStatus.OK).Select(k => k.Item + " " + k.Expected + " vs " + k.Actual).ToArray()));
            MkvFile f;
            Dictionary<int, OutTrack> ot = OutRead.Read(outFile, out f);
            Eq(-4L, ot[4].Ms[0], "primo blocco DTS a -4 ms come nel remux completo");
            Ok(ot[1].El.Count > 0 && ot[1].Rpu.Count == ot[1].Ms.Count, "Dolby Vision: EL e una RPU per frame anche nell'estratto");
            byte[] head = ex.Raw["dts"].ToArray().Take((int)ot[4].Raw.Length).ToArray();
            Ok(ot[4].Raw.Length > 0 && head.SequenceEqual(ot[4].Raw.ToArray()), "DTS dell'estratto = prefisso esatto dei byte generati, dal primo frame");
            byte[] thd = ex.Raw["thd"].ToArray().Take((int)ot[2].Raw.Length).ToArray();
            Ok(ot[2].Raw.Length > 0 && thd.SequenceEqual(ot[2].Raw.ToArray()), "TrueHD dell'estratto invariato");
        }

        static void T_Analysis(string name)
        {
            string d = Dir(name), root = Path.Combine(d, "disco");
            Fx.Disc(root, new FxOptions { Kind = "p7" });
            AnalysisResult a = Analyzer.Analyze(NewSettings(d), Path.Combine(root, "BDMV"), new CancelFlag(), new JobState());
            Eq(1, a.Sources.Count, "una sorgente (anche indicando la cartella BDMV)");
            Eq(3, a.Sources[0].Titles.Count, "tre playlist elencate");
            Title main = FindTitle(a, "00001.mpls"), rev = FindTitle(a, "00004.mpls"), ext = FindTitle(a, "00003.mpls");
            Ok(main.Flags.Ambiguous && rev.Flags.Ambiguous, "00001 e 00004 hanno la stessa durata: ambigue, nessuna scelta automatica");
            Ok(ext.Flags.ProbableExtra && !main.Flags.ProbableExtra, "00003 breve = extra");
            Ok(main.Scanned && main.Tracks[0].Dovi.Found && main.Tracks[0].HasHdr10Plus && main.Tracks[0].HasMastering, "analisi: DV, HDR10, HDR10+ rilevati");
            Eq(5, main.Tracks.Count, "tracce pianificate (con core AC-3)");
            bool threw = false;
            try { Jobs.NewRequest(main, d, "", false, false); } catch (InvalidOperationException) { threw = true; }
            Ok(threw, "titolo ambiguo: senza conferma esplicita il job non parte");
            threw = false;
            try { Jobs.NewRequest(ext, d, "", true, false); } catch (InvalidOperationException) { threw = true; }
            Ok(threw, "extra breve: senza conferma esplicita il job non parte");
        }

        static void Blocked(string name, FxOptions o, string expectText, bool atAnalysis = true)
        {
            string d = Dir(name), root = Path.Combine(d, "disco"), dest = Path.Combine(d, "uscita");
            Directory.CreateDirectory(dest);
            Fx.Disc(root, o, false);
            Settings s = NewSettings(d);
            AnalysisResult a = Analyzer.Analyze(s, root, new CancelFlag(), new JobState());
            Title t = FindTitle(a, "00001.mpls");
            if (atAnalysis) Ok(t.Blockers.Any(b => b.IndexOf(expectText, StringComparison.OrdinalIgnoreCase) >= 0), "motivo di blocco atteso '" + expectText + "', trovati: " + string.Join(" | ", t.Blockers.ToArray()));
            JobResult r = RunJob(s, t, dest);
            Ok(r.Status == "Bloccato" || r.Status == "Errore" || r.Status == "Non conforme", "esito di rifiuto, ottenuto " + r.Status);
            Ok(!r.Published, "nulla di pubblicato");
            Ok(r.Reasons.Any(x => x.IndexOf(expectText, StringComparison.OrdinalIgnoreCase) >= 0), "il motivo '" + expectText + "' deve comparire nell'esito: " + Reasons(r));
            NoOutput(dest);
        }

        static void Mutation(string name, FxOptions o, Func<int, long, byte[], byte[]> mut, string expectItem)
        {
            string d = Dir(name), root = Path.Combine(d, "disco"), dest = Path.Combine(d, "uscita");
            Directory.CreateDirectory(dest);
            Fx.Disc(root, o, false);
            Settings s = NewSettings(d);
            Title t = FindTitle(Analyzer.Analyze(s, root, new CancelFlag(), new JobState()), "00001.mpls");
            JobResult r;
            RemuxResult.TestMutation = mut;
            try { r = RunJob(s, t, dest); }
            finally { RemuxResult.TestMutation = null; }
            Eq("Non conforme", r.Status, "esito con difetto simulato del muxer");
            Ok(!r.Published, "non pubblicato");
            Ok(r.Checks.Any(k => k.Status == CheckStatus.NonConforme && k.Item.IndexOf(expectItem, StringComparison.OrdinalIgnoreCase) >= 0), "controllo '" + expectItem + "' Non conforme: " + Reasons(r));
            NoOutput(dest);
        }

        // 31 tracce PGS: PMT di centinaia di byte, su piu' pacchetti TS come nei dischi commerciali.
        static void T_BigPmt(string name)
        {
            FullRemux(new FxOptions { Kind = "p7", ExtraPgs = 30 }, name, (ex, ot, f, r) =>
            {
                Eq(5 + 30, f.Tracks.Count, "tracce: 5 + 30 PGS aggiuntive");
                for (int i = 1; i <= 30; i++) CheckRaw(ex, ot, 5 + i, "pgs" + i, MkvIds.Pgs);
                Eq(MkvIds.DvcC, ot[1].Info.DoviType, "descrittore DOVI letto anche con PMT lungo");
            });
        }

        // Disco come quello reale: nessun descrittore DOVI 0xB0. La configurazione viene ricavata, il file NON e' certificato.
        static void T_DvDerived(string name)
        {
            string d = Dir(name), root = Path.Combine(d, "disco"), dest = Path.Combine(d, "uscita");
            Directory.CreateDirectory(dest);
            Fx.Disc(root, new FxOptions { Kind = "p7", NoDovi = true }, false);
            Settings s = NewSettings(d);
            Title t = FindTitle(Analyzer.Analyze(s, root, new CancelFlag(), new JobState()), "00001.mpls");
            Ok(t.Blockers.Count == 0, "con configurazione ricavabile il titolo non e' bloccato: " + string.Join(" | ", t.Blockers.ToArray()));
            Ok(t.Notes.Any(x => x.Contains("RICAVATA")), "nota 'configurazione RICAVATA' nell'analisi");
            TrackPlan v = t.Tracks.First(x => x.Kind == "video");
            Ok(v.Dovi.Derived && v.Dovi.Profile == 7 && v.Dovi.Compat == 6 && v.Dovi.Level == 6, "ricavati profilo 7, compatibilita' 6, livello 06 (3840x2160 @ 23,976): " + v.Dovi.Describe());
            Ok(v.Dovi.Basis.Any(x => x.StartsWith("OSSERVATO")) && v.Dovi.Basis.Any(x => x.StartsWith("INFERITO")), "basi distinte in osservato/inferito");
            // Archivio: per default il DV ricavato blocca PRIMA del remux (nessun temporaneo, nessun file)
            JobResult b0 = RunJob(s, t, dest);
            Eq("Bloccato", b0.Status, "archivio con DV ricavato: bloccato per default");
            Ok(b0.Reasons.Any(x => x.Contains("RICAVATO")) && b0.Checks.Count == 0, "motivo esplicito e nessun remux eseguito: " + Reasons(b0));
            NoOutput(dest);
            Ok(!Directory.Exists(Path.Combine(dest, Jobs.UnverifiedFolder)), "nessuna cartella NON VERIFICATI senza scelta esplicita");
            // scelta esplicita: copia separata contrassegnata NON VERIFICATA, mai pubblicata come conforme
            JobRequest req = Jobs.NewRequest(t, dest, "", true, true);
            req.AllowUnverifiedCopy = true;
            JobResult r = Jobs.Run(s, req, new CancelFlag(), new JobState(), 1L << 40);
            Eq("Non verificabile", r.Status, "esito con configurazione DV ricavata");
            Ok(!r.Published && r.FinalPath.Length == 0, "non pubblicato come conforme");
            Check dv = r.Checks.FirstOrDefault(k => k.Item.StartsWith("Configurazione Dolby Vision"));
            Ok(dv != null && dv.Status == CheckStatus.NonVerificabile && dv.Expected.StartsWith("Ricavato, non verificabile"), "controllo DV 'Ricavato, non verificabile'");
            Ok(r.Checks.Where(k => k != dv).All(k => k.Status == CheckStatus.OK), "tutti gli altri controlli OK: " + string.Join(" | ", r.Checks.Where(k => k != dv && k.Status != CheckStatus.OK).Select(k => k.Item).ToArray()));
            NoOutput(dest);
            Ok(r.UnverifiedPath.Length > 0 && File.Exists(r.UnverifiedPath), "copia NON VERIFICATA presente: " + r.UnverifiedPath);
            Ok(Path.GetDirectoryName(r.UnverifiedPath) == Path.Combine(PathUtil.Full(dest), Jobs.UnverifiedFolder) && Path.GetFileName(r.UnverifiedPath).Contains("[NON VERIFICATO]"), "copia nella sottocartella separata e contrassegnata nel nome");
            Ok(File.Exists(Path.ChangeExtension(r.UnverifiedPath, ".report.txt")), "report accanto alla copia NON VERIFICATA");
            // seconda esecuzione: mai sovrascrivere
            JobResult r2 = Jobs.Run(s, req, new CancelFlag(), new JobState(), 1L << 40);
            Ok(r2.UnverifiedPath != r.UnverifiedPath && File.Exists(r.UnverifiedPath) && File.Exists(r2.UnverifiedPath), "seconda copia con nome nuovo, la prima intatta");

            // livelli dalla Tabella 4 di Dolby Vision Profiles and Levels v1.5
            Eq(6, DoviDerivation.LevelFor(3840, 2160, 24, 1), "livello 06 a 24 fps (limite esatto 199.065.600)");
            Eq(7, DoviDerivation.LevelFor(3840, 2160, 25, 1), "livello 07 a 25 fps");
            Eq(9, DoviDerivation.LevelFor(3840, 2160, 60000, 1001), "livello 09 a 59,94 fps");
            Eq(3, DoviDerivation.LevelFor(1920, 1080, 24000, 1001), "livello 03 per 1080p24");
        }

        // Estratto di collaudo: taglio sul primo IRAP dopo 0,5 s, verifica completa sull'estratto.
        static void T_Excerpt(string name)
        {
            string d = Dir(name), root = Path.Combine(d, "disco"), dest = Path.Combine(d, "uscita");
            Directory.CreateDirectory(dest);
            FxExpect ex = Fx.Disc(root, new FxOptions { Kind = "p7", TwoClips = false }, false);
            Settings s = NewSettings(d);
            Title t = FindTitle(Analyzer.Analyze(s, root, new CancelFlag(), new JobState()), "00001.mpls");
            ProbeResult pr = Remux.Probe(t, Remux.ProbeBytesJob, new CancelFlag());
            Analyzer.ApplyScan(t, pr);
            Remux.ExcerptPlan plan = Remux.PlanExcerpt(t, 0.5, new CancelFlag());
            Eq("", plan.Error, "pianificazione dell'estratto");
            Eq(90000L, plan.CutPts, "taglio sul keyframe a 1,000 s (GOP di 24 fotogrammi)");
            Title et = Remux.ExcerptTitle(t, plan);
            string outFile = Path.Combine(dest, "estratto.mkv");
            RemuxResult rr = Remux.Run(et, pr, outFile, new CancelFlag(), new JobState(), plan);
            Ok(rr.Ok, "remux dell'estratto: " + string.Join(" | ", rr.Errors.ToArray()));
            Dictionary<int, OutputTrackDigest> od = new Dictionary<int, OutputTrackDigest>();
            MkvFile mf = Verify.ReadOutput(outFile, od, rr.Tracks.Where(x => x.IsVideo).ToDictionary(x => x.Number, x => x.Hevc), new CancelFlag(), new JobState(), rr.OutputBytes);
            List<Check> checks = Verify.Compare(et, rr, mf, od);
            Eq("Verificato", Verify.Overall(checks), "estratto verificato: " + string.Join(" | ", checks.Where(k => k.Status != CheckStatus.OK).Select(k => k.Item + " " + k.Expected + " vs " + k.Actual).ToArray()));
            MkvFile f;
            Dictionary<int, OutTrack> ot = OutRead.Read(outFile, out f);
            Eq(plan.VideoPts.Count, ot[1].Ms.Count, "frame video = access unit prima del taglio");
            // ordine di decodifica I0 P3 B1 B2 ... P21 B19 B20 I24 B22 B23: i B 22-23 seguono l'IRAP e lo referenziano, quindi restano fuori
            Eq(22, ot[1].Ms.Count, "22 frame: quelli che precedono l'IRAP in ordine di decodifica");
            Eq(1000.0, f.DurationMs, "durata = taglio");
            Ok(ot[1].Keys == 1, "un solo keyframe (l'IRAP iniziale)");
            Eq(ot[1].Ms.Count, ot[1].Rpu.Count, "una RPU per frame");
            Ok(ot[1].El.Count > 0, "EL presente");
            Ok(ot[2].Ms.Count > 0 && ot[2].Ms.Max() < 1000 && ot[4].Ms.Count > 0 && ot[4].Ms.Max() < 1000, "audio presente e tutto prima del taglio");
            long full = ex.Raw["thd"].Length;
            Ok(ot[2].Raw.Length > 0 && ot[2].Raw.Length < full, "TrueHD dell'estratto e' una parte dei byte sorgente");
            byte[] head = ex.Raw["thd"].ToArray().Take((int)ot[2].Raw.Length).ToArray();
            Ok(head.SequenceEqual(ot[2].Raw.ToArray()), "TrueHD dell'estratto = prefisso esatto dei byte generati");
        }

        // Compatibilita' Jellyfin su un disco P7 come quello reale (DV ricavato): copia separata con il solo base layer HDR10,
        // audio scelto copiato senza conversione, PGS mai predefiniti; il DV escluso non deve comparire.
        static void T_Jellyfin(string name) { JellyfinTest(name, false); }

        static void JellyfinTest(string name, bool splitHevcPes)
        {
            string d = Dir(name), root = Path.Combine(d, "disco"), dest = Path.Combine(d, "uscita");
            Directory.CreateDirectory(dest);
            FxExpect ex = Fx.Disc(root, new FxOptions { Kind = "p7", NoDovi = true, SplitHevcPes = splitHevcPes }, false);
            Settings s = NewSettings(d);
            Title t = FindTitle(Analyzer.Analyze(s, root, new CancelFlag(), new JobState()), "00001.mpls");
            string def;
            List<string> keys = Compat.DefaultSelection(t, out def);
            TrackPlan core = t.Tracks.First(x => x.Coding == 0x83 && x.Role == "core");
            Ok(keys.Contains(core.Key) && !keys.Contains(t.Tracks.First(x => x.Coding == 0x83 && x.Role == "main").Key), "per l'italiano si propone il Dolby Digital (core AC-3), non il TrueHD");
            Eq(core.Key, def, "audio predefinito: italiano");
            List<string> cb = new List<string>();
            Title c = Compat.Build(t, keys, def, cb);
            string plan = Compat.PlanText(t, c, cb);
            Eq(0, cb.Count, "copia eseguibile: " + string.Join(" | ", cb.ToArray()));
            Ok(plan.Contains("ESCLUSO") && plan.Contains("Enhancement Layer PID 0x1015") && plan.Contains("CONVERTITO: nulla") && plan.Contains("MP4 H.264/AAC: NON creata") && plan.Contains("[SAM22]"), "piano con escluso / convertito / limiti e fonti");
            Ok(!plan.Contains("Traccia italiana Dolby Digital 5.1: NON creata"), "l'italiano Dolby Digital esiste gia' (core AC-3): nessuna aggiunta necessaria");
            JobRequest req = Jobs.NewRequest(t, dest, "", true, true);
            req.Mode = "jellyfin"; req.CompatKeys = keys; req.CompatDefaultAudio = def;
            JobResult r = Jobs.Run(s, req, new CancelFlag(), new JobState(), 1L << 40);
            Eq("Verificato", r.Status, "copia di compatibilita' verificata: " + Reasons(r) + " " + string.Join(" | ", r.Checks.Where(k => k.Status != CheckStatus.OK).Select(k => k.Item + ": " + k.Actual).ToArray()));
            Ok(r.Published && Path.GetFileName(r.FinalPath).EndsWith(" - Jellyfin.mkv"), "pubblicata con nome distinto dall'archivio: " + r.FinalPath);
            Ok(r.Checks.Any(k => k.Item.StartsWith("Dolby Vision escluso") && k.Status == CheckStatus.OK), "controllo esplicito: DV escluso");
            Ok(r.PlanText.Length > 0 && File.ReadAllText(r.ReportTxt).Contains("PIANO MOSTRATO PRIMA DELL'AVVIO"), "piano nel report");
            MkvFile f;
            Dictionary<int, OutTrack> ot = OutRead.Read(r.FinalPath, out f);
            Eq(4, f.Tracks.Count, "video + AC-3 ita + DTS eng + PGS ita");
            Ok(ot[1].El.Count == 0 && ot[1].Rpu.Count == 0 && f.Track(1).DoviRecord == null, "nessun EL, RPU o configurazione DV nella copia");
            Eq(ex.Video.PtsDecodeOrder.Count, ot[1].Ms.Count, "tutte le access unit del base layer");
            Eq("A_AC3", f.Track(2).CodecId, "audio 2 = Dolby Digital");
            Ok(f.Track(2).Default && !f.Track(3).Default && !f.Track(4).Default, "default solo sull'audio italiano; PGS mai predefinito");
            Ok(ot[2].Raw.ToArray().SequenceEqual(ex.Raw["thdcore"].ToArray()), "AC-3 copiato byte per byte");
            Ok(ot[3].Raw.ToArray().SequenceEqual(ex.Raw["dts"].ToArray()), "DTS copiato byte per byte");
            // l'archivio con DV ricavato resta bloccato per default: la copia di compatibilita' non lo sostituisce
            Eq("Bloccato", RunJob(s, t, dest).Status, "archivio ancora bloccato");
            // Dolby Vision profilo 5 (nessun base layer compatibile): nessuna copia senza ricodifica
            TrackPlan v = c.Tracks[0].Clone(); v.Dovi = new DoviConfig { Found = true, Profile = 5, Compat = 0, Level = 6 };
            Title t5 = new Title(); t5.Tracks.Add(v); t5.Tracks.AddRange(t.Tracks.Where(x => x.Kind != "video"));
            List<string> cb5 = new List<string>(); Compat.Build(t5, keys, def, cb5);
            Ok(cb5.Any(x => x.Contains("profilo 5")), "profilo 5 bloccato: servirebbe tone mapping");
            // profilo 8.1 (RPU dentro il base layer, configurazione dichiarata): bloccato, la copia conterrebbe ancora il DV
            TrackPlan v8 = c.Tracks[0].Clone(); v8.Dovi = new DoviConfig { Found = true, Profile = 8, Compat = 1, Level = 6 }; v8.HasRpu = true;
            Title t8 = new Title(); t8.Tracks.Add(v8); t8.Tracks.AddRange(t.Tracks.Where(x => x.Kind != "video"));
            List<string> cb8 = new List<string>(); Compat.Build(t8, keys, def, cb8);
            Ok(cb8.Any(x => x.Contains("strato singolo")), "profilo 8 a strato singolo bloccato");
            // non 4K o senza HDR10: la copia non si applica (entrambe le condizioni sono richieste)
            TrackPlan vh = c.Tracks[0].Clone(); vh.Width = 1920;
            Title th = new Title(); th.Tracks.Add(vh); th.Tracks.AddRange(t.Tracks.Where(x => x.Kind != "video"));
            List<string> cbh = new List<string>(); Compat.Build(th, keys, def, cbh);
            Ok(cbh.Any(x => x.Contains("4K HDR10")), "video HDR non 4K bloccato");
        }

        // Estratto che parte a meta' clip: IRAP di partenza, immagini leading escluse, audio da un sync, PGS da inizio epoca.
        static void T_ExcerptStart(string name)
        {
            string d = Dir(name), root = Path.Combine(d, "disco"), dest = Path.Combine(d, "uscita");
            Directory.CreateDirectory(dest);
            Fx.Disc(root, new FxOptions { Kind = "p7", TwoClips = false, Frames = 96 }, false);
            Settings s = NewSettings(d);
            Title t = FindTitle(Analyzer.Analyze(s, root, new CancelFlag(), new JobState()), "00001.mpls");
            ProbeResult pr = Remux.Probe(t, Remux.ProbeBytesJob, new CancelFlag());
            Analyzer.ApplyScan(t, pr);
            Remux.ExcerptPlan plan = Remux.PlanExcerpt(t, 0.9, 1.0, new CancelFlag());
            Eq("", plan.Error, "pianificazione");
            Eq(90000L, plan.StartPts, "inizio sul keyframe a 1,000 s");
            Eq(90000L, plan.CutPts, "fine prima del keyframe a 2,000 s");
            Eq(22, plan.VideoPts.Count, "22 AU: leading del GOP precedente e B dopo l'IRAP finale esclusi");
            Title et = Remux.ExcerptTitle(t, plan);
            string outFile = Path.Combine(dest, "estratto.mkv");
            RemuxResult rr = Remux.Run(et, pr, outFile, new CancelFlag(), new JobState(), plan);
            Ok(rr.Ok, "remux: " + string.Join(" | ", rr.Errors.ToArray()));
            Dictionary<int, OutputTrackDigest> od = new Dictionary<int, OutputTrackDigest>();
            MkvFile mf = Verify.ReadOutput(outFile, od, rr.Tracks.Where(x => x.IsVideo).ToDictionary(x => x.Number, x => x.Hevc), new CancelFlag(), new JobState(), rr.OutputBytes);
            List<Check> checks = Verify.Compare(et, rr, mf, od);
            Eq("Verificato", Verify.Overall(checks), "estratto verificato: " + string.Join(" | ", checks.Where(k => k.Status != CheckStatus.OK).Select(k => k.Item + " " + k.Expected + " vs " + k.Actual).ToArray()));
            MkvFile f;
            Dictionary<int, OutTrack> ot = OutRead.Read(outFile, out f);
            Eq(0L, ot[1].Ms.Min(), "il video dell'estratto parte da 0");
            Ok(ot[1].Keys >= 1, "primo frame chiave");
            byte[] thd = ot[2].Raw.ToArray();
            Ok(thd.Length > 8 && thd[4] == 0xF8 && thd[5] == 0x72 && thd[6] == 0x6F && thd[7] == 0xBA, "TrueHD inizia con un major sync");
            Ok(ot[2].Ms.Min() >= 0 && ot[2].Ms.Max() < 1000, "TrueHD nell'intervallo");
            Ok(ot.ContainsKey(5) && ot[5].Ms.Count >= 1 && ot[5].Ms.Min() == 0, "display set PGS (inizio epoca) a 0 ms");
            Ok(Remux.PlanExcerpt(t, 30, 1.0, new CancelFlag()).Error.Length > 0, "inizio oltre la clip: errore esplicito");
            // estratto della copia di compatibilita': TrueHD escluso sullo stesso PID del core AC-3 copiato
            string defA; List<string> cb = new List<string>();
            Title ct = Compat.Build(t, Compat.DefaultSelection(t, out defA), defA, cb);
            Eq(0, cb.Count, "copia di compatibilita' eseguibile");
            Remux.ExcerptPlan cp = Remux.PlanExcerpt(ct, 0.9, 1.0, new CancelFlag());
            Title cet = Remux.ExcerptTitle(ct, cp);
            string cOut = Path.Combine(dest, "estratto-jellyfin.mkv");
            RemuxResult crr = Remux.Run(cet, pr, cOut, new CancelFlag(), new JobState(), cp);
            Ok(crr.Ok && crr.ExcludedPes > 0, "remux con PES esclusi di proposito: " + string.Join(" | ", crr.Errors.ToArray()));
            Dictionary<int, OutputTrackDigest> cod = new Dictionary<int, OutputTrackDigest>();
            MkvFile cmf = Verify.ReadOutput(cOut, cod, crr.Tracks.Where(x => x.IsVideo).ToDictionary(x => x.Number, x => x.Hevc), new CancelFlag(), new JobState(), crr.OutputBytes);
            List<Check> cch = Verify.Compare(cet, crr, cmf, cod);
            Eq("Verificato", Verify.Overall(cch), "estratto Jellyfin verificato: " + string.Join(" | ", cch.Where(k => k.Status != CheckStatus.OK).Select(k => k.Item + " " + k.Actual).ToArray()));
        }

        static void T_NoOverwrite(string name)
        {
            string d = Dir(name), root = Path.Combine(d, "disco"), dest = Path.Combine(d, "uscita");
            Directory.CreateDirectory(dest);
            Fx.Disc(root, new FxOptions { Kind = "avc", TwoClips = false }, false);
            Settings s = NewSettings(d);
            Title t = FindTitle(Analyzer.Analyze(s, root, new CancelFlag(), new JobState()), "00001.mpls");
            string existing = Path.Combine(dest, Jobs.DefaultOutputName(t) + ".mkv");
            File.WriteAllText(existing, "file preesistente da non toccare");
            JobResult r = RunJob(s, t, dest);
            Eq("Verificato", r.Status, "esito");
            Ok(r.FinalPath.EndsWith(" (2).mkv"), "nome alternativo ' (2)': " + r.FinalPath);
            Eq("file preesistente da non toccare", File.ReadAllText(existing), "file esistente intatto");
        }

        static void T_DestChecks(string name)
        {
            string d = Dir(name), root = Path.Combine(d, "disco");
            Fx.Disc(root, new FxOptions { Kind = "avc", TwoClips = false }, false);
            Settings s = NewSettings(d);
            Title t = FindTitle(Analyzer.Analyze(s, root, new CancelFlag(), new JobState()), "00001.mpls");
            string inside = Path.Combine(root, "dentro"); Directory.CreateDirectory(inside);
            JobResult r = RunJob(s, t, inside);
            Ok(r.Status == "Bloccato" && r.Reasons.Any(x => x.Contains("dentro la struttura del disco")), "destinazione dentro il disco: " + Reasons(r));
            string target = Path.Combine(d, "vera"), junc = Path.Combine(d, "giunzione");
            Directory.CreateDirectory(target);
            Process p = Process.Start(new ProcessStartInfo("cmd.exe", "/c mklink /J \"" + junc + "\" \"" + target + "\"") { UseShellExecute = false, CreateNoWindow = true });
            p.WaitForExit();
            Ok(Directory.Exists(junc) && PathUtil.IsReparse(junc), "giunzione di prova creata");
            r = RunJob(s, t, junc);
            Ok(r.Status == "Bloccato" && r.Reasons.Any(x => x.Contains("reparse")), "destinazione reparse point: " + Reasons(r));
            Ok(Directory.GetFileSystemEntries(target).Length == 0, "nulla scritto attraverso la giunzione");
            Directory.Delete(junc, false);
            string out2 = Path.Combine(d, "poco-spazio"); Directory.CreateDirectory(out2);
            r = RunJob(s, t, out2, null, 1000);
            Ok(r.Status == "Bloccato" && r.Reasons.Any(x => x.Contains("Spazio insufficiente")), "spazio insufficiente: " + Reasons(r));
        }

        static void T_Cancel(string name)
        {
            string d = Dir(name), root = Path.Combine(d, "disco"), dest = Path.Combine(d, "uscita");
            Directory.CreateDirectory(dest);
            Fx.Disc(root, new FxOptions { Kind = "p7" }, false);
            Settings s = NewSettings(d);
            Title t = FindTitle(Analyzer.Analyze(s, root, new CancelFlag(), new JobState()), "00001.mpls");
            string existing = Path.Combine(dest, Jobs.NewRequest(t, dest, "", true, true).OutputName + ".mkv");   // file omonimo gia' presente
            byte[] old = Encoding.UTF8.GetBytes("file esistente da non toccare");
            File.WriteAllBytes(existing, old);
            DateTime when = File.GetLastWriteTimeUtc(existing);
            CancelFlag c = new CancelFlag();
            int n = 0;
            RemuxResult.TestMutation = (tr, seq, data) => { if (++n == 30) c.Cancel(); return data; };
            JobResult r;
            try { r = RunJob(s, t, dest, c); } finally { RemuxResult.TestMutation = null; }
            Eq("Annullato", r.Status, "esito dopo annullamento");
            Ok(!r.Published, "nulla pubblicato");
            Ok(File.ReadAllBytes(existing).SequenceEqual(old) && File.GetLastWriteTimeUtc(existing) == when, "file omonimo esistente intatto (contenuto e data)");
            Eq(1, Directory.GetFiles(dest, "*.mkv").Length, "solo il file preesistente");
            Eq(0, Directory.GetDirectories(dest, ".brs-tmp-*").Length, "temporaneo rimosso");
        }

        // Cartella dati: accanto all'exe se scrivibile, altrimenti quella dell'utente (la cartella dell'utente non viene creata dal test).
        static void T_DataDirFallback(string name)
        {
            string d = Dir(name), exeDir = Path.Combine(d, "programma protetto"), user = Path.Combine(d, "dati utente (non creata)");
            Directory.CreateDirectory(exeDir);
            Eq(exeDir, Settings.ChooseDataDir(exeDir, user), "cartella dell'exe scrivibile: uso portatile");
            System.Security.Principal.SecurityIdentifier me = System.Security.Principal.WindowsIdentity.GetCurrent().User;
            System.Security.AccessControl.FileSystemAccessRule deny = new System.Security.AccessControl.FileSystemAccessRule(me,
                System.Security.AccessControl.FileSystemRights.CreateFiles | System.Security.AccessControl.FileSystemRights.CreateDirectories | System.Security.AccessControl.FileSystemRights.AppendData,
                System.Security.AccessControl.InheritanceFlags.None, System.Security.AccessControl.PropagationFlags.None, System.Security.AccessControl.AccessControlType.Deny);
            DirectoryInfo di = new DirectoryInfo(exeDir);
            System.Security.AccessControl.DirectorySecurity ds = di.GetAccessControl(); ds.AddAccessRule(deny); di.SetAccessControl(ds);
            string got;
            try { got = Settings.ChooseDataDir(exeDir, user); }
            finally { ds = di.GetAccessControl(); ds.RemoveAccessRule(deny); di.SetAccessControl(ds); }
            Eq(user, got, "cartella dell'exe non scrivibile: dati nella cartella dell'utente");
            Eq(0, Directory.GetFileSystemEntries(exeDir).Length, "nessun residuo della prova di scrittura");
            Ok(Settings.DataDir.Length > 0, "cartella dati risolta");
        }

        // FAT32 non ammette file oltre 4 GB: blocco preventivo; exFAT/NTFS ammessi.
        static void T_Fat32Dest(string name)
        {
            string d = Dir(name), root = Path.Combine(d, "disco"), dest = Path.Combine(d, "uscita");
            Directory.CreateDirectory(dest);
            Fx.Disc(root, new FxOptions { Kind = "avc", TwoClips = false }, false);
            Settings s = NewSettings(d);
            Title t = FindTitle(Analyzer.Analyze(s, root, new CancelFlag(), new JobState()), "00001.mpls");
            Ok(Disk.FileSystemName(dest).Length > 0, "file system reale della cartella di test letto: " + Disk.FileSystemName(dest));
            long est = t.EstimatedBytes;
            try
            {
                Disk.TestFileSystemOverride = x => "FAT32";
                t.EstimatedBytes = 5L << 30;
                JobResult r = RunJob(s, t, dest);
                Ok(r.Status == "Bloccato" && r.Reasons.Any(x => x.Contains("FAT32") && x.Contains("4 GB")), "FAT32 con titolo oltre 4 GB bloccato: " + Reasons(r));
                NoOutput(dest);
                t.EstimatedBytes = est;
                Eq("Verificato", RunJob(s, t, dest).Status, "FAT32 con titolo piccolo: ammesso");
                Disk.TestFileSystemOverride = x => "exFAT";
                t.EstimatedBytes = 5L << 30;
                JobResult r2 = RunJob(s, t, dest);
                Ok(!r2.Reasons.Any(x => x.Contains("4 GB")), "exFAT non bloccato per la dimensione: " + Reasons(r2));
            }
            finally { Disk.TestFileSystemOverride = null; t.EstimatedBytes = est; }
        }


        // Percorsi con spazi e caratteri non ASCII per sorgente, destinazione, report e nome del file.
        static void T_UnicodePaths(string name)
        {
            string d = Dir(name), root = Path.Combine(d, "Disco con spazi è ü 日本 ✓"), dest = Path.Combine(d, "Uscita – perché 映画");
            Directory.CreateDirectory(dest);
            Fx.Disc(root, new FxOptions { Kind = "avc", TwoClips = false }, false);
            Settings s = NewSettings(d); s.ReportsDir = Path.Combine(d, "Report è 日本");
            Title t = FindTitle(Analyzer.Analyze(s, root, new CancelFlag(), new JobState()), "00001.mpls");
            JobRequest q = new JobRequest { Id = Guid.NewGuid().ToString("N"), Title = t, Destination = dest, OutputName = "Film – è ü 日本 (2026)" };
            JobResult r = Jobs.Run(s, q, new CancelFlag(), new JobState(), 1L << 40);
            Eq("Verificato", r.Status, "esito con percorsi Unicode: " + Reasons(r));
            Ok(r.Published && File.Exists(r.FinalPath) && Path.GetFileName(r.FinalPath) == "Film – è ü 日本 (2026).mkv", "nome Unicode conservato: " + r.FinalPath);
            Ok(File.Exists(r.ReportTxt) && File.ReadAllText(r.ReportTxt, Encoding.UTF8).Contains("日本"), "report scritto in cartella Unicode e testo UTF-8");
        }

        // Destinazione senza permesso di scrittura per l'utente attuale (ACL di prova sulla sola cartella del test).
        static void T_ReadOnlyDest(string name)
        {
            string d = Dir(name), root = Path.Combine(d, "disco"), dest = Path.Combine(d, "uscita protetta");
            Directory.CreateDirectory(dest);
            Fx.Disc(root, new FxOptions { Kind = "avc", TwoClips = false }, false);
            Settings s = NewSettings(d);
            Title t = FindTitle(Analyzer.Analyze(s, root, new CancelFlag(), new JobState()), "00001.mpls");
            System.Security.Principal.SecurityIdentifier me = System.Security.Principal.WindowsIdentity.GetCurrent().User;
            System.Security.AccessControl.FileSystemAccessRule deny = new System.Security.AccessControl.FileSystemAccessRule(me,
                System.Security.AccessControl.FileSystemRights.CreateFiles | System.Security.AccessControl.FileSystemRights.CreateDirectories | System.Security.AccessControl.FileSystemRights.AppendData,
                System.Security.AccessControl.InheritanceFlags.None, System.Security.AccessControl.PropagationFlags.None, System.Security.AccessControl.AccessControlType.Deny);
            DirectoryInfo di = new DirectoryInfo(dest);
            System.Security.AccessControl.DirectorySecurity ds = di.GetAccessControl();
            ds.AddAccessRule(deny); di.SetAccessControl(ds);
            JobResult r;
            try { r = RunJob(s, t, dest); }
            finally { ds = di.GetAccessControl(); ds.RemoveAccessRule(deny); di.SetAccessControl(ds); }
            Ok(r.Status == "Bloccato" && r.Reasons.Any(x => x.Contains("non e' scrivibile")), "destinazione non scrivibile bloccata prima del remux: " + Reasons(r));
            Eq(0, Directory.GetFileSystemEntries(dest).Length, "nessun file o cartella creati nella destinazione");
        }

        // Disco pieno durante la scrittura: errore chiaro, nessuna pubblicazione, temporaneo rimosso, file esistente intatto.
        static void T_DiskFull(string name)
        {
            string d = Dir(name), root = Path.Combine(d, "disco"), dest = Path.Combine(d, "uscita");
            Directory.CreateDirectory(dest);
            Fx.Disc(root, new FxOptions { Kind = "p7" }, false);
            Settings s = NewSettings(d);
            Title t = FindTitle(Analyzer.Analyze(s, root, new CancelFlag(), new JobState()), "00001.mpls");
            string existing = Path.Combine(dest, Jobs.NewRequest(t, dest, "", true, true).OutputName + ".mkv");   // stesso nome che il job userebbe
            File.WriteAllBytes(existing, new byte[] { 1, 2, 3, 4 });
            int n = 0;
            RemuxResult.TestMutation = (tr, seq, data) => { if (++n == 25) { IOException ex = new IOException("There is not enough space on the disk.", unchecked((int)0x80070070)); throw ex; } return data; };
            JobResult r;
            try { r = RunJob(s, t, dest); } finally { RemuxResult.TestMutation = null; }
            Ok(r.Status == "Errore" && r.Reasons.Any(x => x.Contains("Spazio su disco esaurito")), "disco pieno segnalato: " + Reasons(r));
            Ok(!r.Published, "nulla pubblicato");
            Ok(File.ReadAllBytes(existing).SequenceEqual(new byte[] { 1, 2, 3, 4 }), "file esistente con lo stesso nome intatto");
            Eq(1, Directory.GetFiles(dest, "*.mkv").Length, "solo il file preesistente");
            Eq(0, Directory.GetDirectories(dest, ".brs-tmp-*").Length, "temporaneo rimosso");
        }

        // MKV oltre 4 GiB: scrittura e rilettura completa con offset a 64 bit (cluster, cues, SeekHead, hash di ogni blocco).
        static void T_Over4GB(string name)
        {
            string d = Dir(name), path = Path.Combine(d, "grande.mkv");
            const int blockBytes = 1 << 20; const int blocks = 4400;   // ~4,3 GiB di payload
            List<MkvTrackHeader> hs = new List<MkvTrackHeader> { new MkvTrackHeader { Number = 1, Type = 1, CodecId = "V_MPEG4/ISO/AVC", Width = 1920, Height = 1080, CodecPrivate = new byte[] { 1, 0x64, 0, 0x28, 0xFF, 0xE0, 0 }, Default = true } };
            byte[] buf = new byte[blockBytes];
            System.Security.Cryptography.SHA256 wsha = System.Security.Cryptography.SHA256.Create();
            Random rnd = new Random(4242);
            try
            {
                using (MkvWriter w = new MkvWriter(path))
                {
                    hs[0].Uid = w.NewUid(); w.VideoTrack = 1;
                    w.Begin("oltre 4 GB", hs, null);
                    for (int i = 0; i < blocks; i++)
                    {
                        rnd.NextBytes(buf); buf[0] = (byte)i; buf[1] = (byte)(i >> 8);
                        wsha.TransformBlock(buf, 0, buf.Length, null, 0);
                        w.Write(1, i * 32L, true, buf, 32);
                    }
                    w.Finish(blocks * 32.0);
                }
                wsha.TransformFinalBlock(new byte[0], 0, 0);
                long len = new FileInfo(path).Length;
                Ok(len > (1L << 32) + (64L << 20), "file oltre 4 GiB: " + len + " byte");
                System.Security.Cryptography.SHA256 rsha = System.Security.Cryptography.SHA256.Create();
                long nb = 0, lastTs = -1; bool order = true;
                MkvReader rd = new MkvReader(path, null);
                rd.OnBlock = (tr, ms, key, data, off, l) => { rsha.TransformBlock(data, off, l, null, 0); if (ms <= lastTs) order = false; lastTs = ms; nb++; };
                MkvFile f = rd.Read();
                rsha.TransformFinalBlock(new byte[0], 0, 0);
                Eq(0, f.Problems.Count, "nessun problema strutturale: " + string.Join(" | ", f.Problems.ToArray()));
                Eq((long)blocks, nb, "blocchi riletti");
                Ok(order, "timestamp crescenti");
                Ok(wsha.Hash.SequenceEqual(rsha.Hash), "payload identico (SHA-256 di tutti i blocchi)");
                Ok(f.CuePoints >= f.Clusters && f.Clusters > 100, "cues e cluster presenti anche oltre 4 GiB: " + f.CuePoints + " / " + f.Clusters);
                Ok(f.MaxCuePosition > (1L << 32), "almeno un cue punta oltre 4 GiB: " + f.MaxCuePosition);
                Eq((long)(blocks * 32), (long)Math.Round(f.DurationMs), "durata");
                // Verifica end-to-end del confronto copie oltre la barriera dei 4 GiB, senza creare un secondo file enorme.
                JobResult report = new JobResult {
                    JobId = Guid.NewGuid().ToString("N"), Title = "Fixture 4 GiB", Published = true, Status = "Verificato",
                    FinalPath = path, OutputSha256 = f.Sha256, OutputBytes = len
                };
                Jobs.WriteReport(NewSettings(d), report);
                long finalRead = 0;
                CopyResult copy = CopyCheck.Compare(report.ReportJson, path, null, (done, total) => finalRead = done);
                Ok(copy.Status == CopyStatus.Identical && finalRead == len, "controllo copia completo oltre 4 GiB");
            }
            finally { try { if (File.Exists(path)) File.Delete(path); } catch { } }   // file creato dal test stesso: 4 GiB non restano su disco
        }

        // L'exe da distribuire non deve contenere percorsi del PC di sviluppo, dell'unita' di collaudo o nomi utente/computer.
        static void T_NoLocalPaths(string name)
        {
            string exe = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)), "BluRayRemuxStudio.exe");
            Ok(File.Exists(exe), "exe dell'app accanto alla cartella tests: " + exe);
            byte[] b = File.ReadAllBytes(exe);
            string a = Encoding.GetEncoding(28591).GetString(b), u = Encoding.Unicode.GetString(b), u1 = Encoding.Unicode.GetString(b, 1, b.Length - 1);
            List<string> bad = new List<string> { "C:\\Users\\", "B:\\", "Spider-Man", "\\Documents\\", ".pdb", Environment.UserName, Environment.MachineName };
            foreach (string k in bad.Where(x => x.Length >= 3))
                Ok(a.IndexOf(k, StringComparison.OrdinalIgnoreCase) < 0 && u.IndexOf(k, StringComparison.OrdinalIgnoreCase) < 0 && u1.IndexOf(k, StringComparison.OrdinalIgnoreCase) < 0, "l'exe non contiene \"" + (k == Environment.UserName || k == Environment.MachineName ? "<nome utente/computer>" : k) + "\"");
        }
        static void T_TruncatedMkv(string name)
        {
            string d = Dir(name), root = Path.Combine(d, "disco"), dest = Path.Combine(d, "uscita");
            Directory.CreateDirectory(dest);
            Fx.Disc(root, new FxOptions { Kind = "avc", TwoClips = false }, false);
            Settings s = NewSettings(d);
            Title t = FindTitle(Analyzer.Analyze(s, root, new CancelFlag(), new JobState()), "00001.mpls");
            JobResult r = RunJob(s, t, dest);
            Eq("Verificato", r.Status, "esito di partenza");
            byte[] all = File.ReadAllBytes(r.FinalPath);
            string cut = Path.Combine(d, "troncato.mkv");
            File.WriteAllBytes(cut, all.Take(all.Length - 777).ToArray());
            bool failed = false;
            try { MkvFile f = new MkvReader(cut, null).Read(); failed = f.Problems.Count > 0; } catch (InvalidDataException) { failed = true; }
            Ok(failed, "il lettore di verifica deve rifiutare un MKV troncato");
            string bad = Path.Combine(d, "alterato.mkv");
            byte[] alt = (byte[])all.Clone();
            alt[alt.Length / 2] ^= 0x01;
            File.WriteAllBytes(bad, alt);
            MkvFile g = null; bool threw = false;
            try { g = new MkvReader(bad, null).Read(); } catch (InvalidDataException) { threw = true; }
            Ok(threw || g.Sha256 != r.OutputSha256, "un byte alterato cambia l'impronta SHA-256 del file");
        }

        static void T_SpsParser(string name)
        {
            HevcSps s = Hevc.ParseSps(Es.HevcSps(3840, 2160, true));
            Eq(3840, s.Width, "larghezza"); Eq(2160, s.Height, "altezza"); Eq(10, s.BitDepthLuma, "bit"); Eq(2, s.ProfileIdc, "profilo");
            Ok(s.VuiParsed && s.ColourDescription, "VUI interpretata (con st_ref_pic_set predetto): " + s.VuiError);
            Eq(9, s.Primaries, "primarie"); Eq(16, s.Transfer, "trasferimento"); Eq(9, s.Matrix, "matrice");
            HevcSps n = Hevc.ParseSps(Es.HevcSps(1920, 1080, false));
            Ok(n.VuiParsed && !n.ColourDescription, "SPS senza VUI");
            byte[] esc = NalW.Escape(new byte[] { 0, 0, 0, 0, 0, 1, 0, 0, 2 });
            Eq("000003000003000100000302", Hex.Of(esc), "emulation prevention in scrittura");
            Eq("000000000001000002", Hex.Of(Rbsp.Unescape(esc, 0, esc.Length)), "emulation prevention in lettura");
        }

        static void T_StaticAutonomy(string name)
        {
            string[] forbidden = { "System.Diagnostics.Process", "Process.Start", "ProcessStartInfo", "System.Net", "WebClient", "HttpWebRequest", "HttpClient", "Socket", "GetEnvironmentVariable", "\"PATH\"", "Registry", "ShellExecute", "makemkv", "ffmpeg.exe", "ffprobe.exe", "mkvmerge.exe", "mediainfo.exe", "dovi_tool.exe", "hdr10plus_tool.exe" };
            List<string> hits = new List<string>();
            if (!Directory.Exists(SrcDir)) Console.WriteLine("     (sorgenti assenti, modalita' kit: controllo dei sorgenti SALTATO, restano i controlli sull'exe)");
            else foreach (string f in Directory.GetFiles(SrcDir, "*.cs").Concat(Directory.GetFiles(Path.Combine(Path.GetDirectoryName(SrcDir), "tools"), "*.cs")))
            {
                string[] lines = File.ReadAllLines(f);
                for (int i = 0; i < lines.Length; i++)
                {
                    string l = lines[i];
                    if (l.TrimStart().StartsWith("//")) continue;
                    foreach (string x in forbidden) if (l.IndexOf(x, StringComparison.OrdinalIgnoreCase) >= 0) hits.Add(Path.GetFileName(f) + ":" + (i + 1) + " " + x);
                    string fn = Path.GetFileName(f);
                    bool ffFile = fn == "Ffmpeg.cs" || fn == "Ac3Track.cs" || fn == "Ac3Ita.cs" || fn == "DtsProva.cs";
                    bool ffOk = fn == "Ffmpeg.cs" && (l.Contains("DllImport(AVCODEC") || l.Contains("DllImport(AVUTIL") || l.Contains("DllImport(AVFILTER") || l.Contains("DllImport(SWRESAMPLE"));
                    // Media Foundation (componente di Windows, System32): ammessa solo in MediaFoundation.cs
                    bool mfOk = fn == "MediaFoundation.cs" && (l.Contains("DllImport(MFPLAT") || l.Contains("DllImport(MFRW"));
                    if (l.Contains("DllImport") && !l.Contains("kernel32.dll") && !ffOk && !mfOk) hits.Add(Path.GetFileName(f) + ":" + (i + 1) + " DllImport non kernel32");
                    if (fn != "MediaFoundation.cs" && (l.IndexOf("mfplat", StringComparison.OrdinalIgnoreCase) >= 0 || l.IndexOf("mfreadwrite", StringComparison.OrdinalIgnoreCase) >= 0)) hits.Add(fn + ":" + (i + 1) + " Media Foundation fuori da MediaFoundation.cs");
                    if (!ffFile && (l.Contains("avcodec") || l.Contains("avfilter") || l.Contains("avutil"))) hits.Add(fn + ":" + (i + 1) + " FFmpeg fuori dal modulo della traccia AC-3 (Ffmpeg.cs / Ac3Track.cs)");
                }
            }
            Ok(hits.Count == 0, "riferimenti vietati nei sorgenti dell'app: " + string.Join("; ", hits.ToArray()));
            string exe = Path.Combine(BuildDir, "BluRayRemuxStudio.exe");
            Ok(File.Exists(exe), "eseguibile compilato presente");
            string[] allowed = { "mscorlib", "System", "System.Core", "System.Web.Extensions", "System.Windows.Forms", "System.Drawing" };
            AssemblyName[] refs = Assembly.ReflectionOnlyLoadFrom(exe).GetReferencedAssemblies();
            string[] extraRefs = refs.Select(x => x.Name).Where(x => !allowed.Contains(x)).ToArray();
            Ok(extraRefs.Length == 0, "assembly referenziati non previsti: " + string.Join(", ", extraRefs));
            string[] files = Directory.GetFiles(BuildDir).Select(Path.GetFileName).Where(x => x.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || x.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)).ToArray();
            Ok(files.Length == 1 && files[0] == "BluRayRemuxStudio.exe", "la build contiene solo BluRayRemuxStudio.exe (nessuna DLL/EXE di terze parti): " + string.Join(", ", files));
            string ffd = Path.Combine(BuildDir, "ffmpeg");
            if (Directory.Exists(ffd))
            {
                string[] ff = Directory.GetFiles(ffd).Select(Path.GetFileName).OrderBy(x => x).ToArray();
                string[] want = FfLib.Dlls.Select(x => x[0]).OrderBy(x => x).ToArray();
                string[] bins = ff.Where(x => x.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || x.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)).ToArray();
                Ok(bins.SequenceEqual(want), "cartella ffmpeg: solo le 6 DLL LGPL verificate, nessun .exe: " + string.Join(", ", bins));
                Ok(ff.Contains("SHA256SUMS.txt") && ff.Contains("LEGGIMI-FFMPEG.txt") && Directory.GetFiles(Path.Combine(ffd, "licenze")).Select(Path.GetFileName).Contains("FFmpeg-COPYING.LGPLv2.1.txt") && Directory.GetFiles(Path.Combine(ffd, "licenze")).Length >= 7, "impronte, istruzioni e licenze (FFmpeg LGPL 2.1, winpthreads, libgcc, mingw-w64) accanto alle DLL");
                foreach (string[] x in FfLib.Dlls) Eq(x[1], FfLib.Sha(Path.Combine(ffd, x[0])), "impronta di " + x[0]);
            }
            else Console.WriteLine("     (cartella ffmpeg assente: l'opzione AC-3 risulta non disponibile)");
            Eq("", Environment.GetEnvironmentVariable("PATH") ?? "", "PATH svuotato durante i test");
        }

        static void T_UiFlow(string name) { UiArchiveFlow(name, new FxOptions { Kind = "p7" }); }

        static void UiArchiveFlow(string name, FxOptions options)
        {
            string d = Dir(name), root = Path.Combine(d, "disco"), dest = Path.Combine(d, "uscita");
            Directory.CreateDirectory(dest);
            Fx.Disc(root, options);
            Settings s = NewSettings(d);
            string fail = null; bool selectedAfterAnalysis = true; JobResult result = null; int titles = 0;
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
                            titles = f.Titles.Items.Count;
                            selectedAfterAnalysis = f.Titles.SelectedItems.Count > 0 || f.BtnStart.Enabled;
                            if (!f.SelectTitleByName("00001.mpls")) { fail = "titolo non selezionabile"; f.Close(); return; }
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
            Eq(3, titles, "titoli elencati nella UI");
            Ok(!selectedAfterAnalysis, "dopo l'analisi nessun titolo e' preselezionato e Avvia e' disabilitato");
            Ok(msgs.Any(m => m.StartsWith("DOMANDA") && m.Contains("durata simile")), "conferma esplicita richiesta per il titolo ambiguo");
            Ok(result != null && result.Status == "Verificato" && result.Published, "job dalla UI: " + (result == null ? "nessun esito" : Reasons(result)));
        }

        // UI con DV ricavato: in Archivio blocca prima di elaborare (senza opzione) e la modalita' Jellyfin mostra il piano prima dell'avvio.
        static void T_UiModes(string name)
        {
            string d = Dir(name), root = Path.Combine(d, "disco"), dest = Path.Combine(d, "uscita");
            Directory.CreateDirectory(dest);
            Fx.Disc(root, new FxOptions { Kind = "p7", NoDovi = true }, false);
            Settings s = NewSettings(d);
            string fail = null, planShown = null, status = null; JobResult result = null; bool blockedNoJob = false;
            // Il preset "Massima compatibilita' TV" non e' implementato: nessun controllo azionabile deve fingere di eseguirlo.
            using (MainForm g = new MainForm(s, Path.Combine(d, "config", "settings2.json")))
            {
                List<Control> all = new List<Control>(); Stack<Control> stk = new Stack<Control>(); stk.Push(g);
                while (stk.Count > 0) { Control x = stk.Pop(); all.Add(x); foreach (Control ch in x.Controls) stk.Push(ch); }
                Ok(!all.Any(x => (x is ButtonBase) && x.Text.IndexOf("Massima compatibilit", StringComparison.OrdinalIgnoreCase) >= 0), "nessun pulsante/opzione per il preset Massima compatibilita' TV");
                Ok(g.LblTvPreset != null && g.LblTvPreset.Text.Contains("NON disponibile"), "il preset e' indicato come non disponibile");
            }
            List<string> msgs = new List<string>();
            using (MainForm f = new MainForm(s, Path.Combine(d, "config", "settings.json")))
            {
                f.SilentMessages = msgs; f.SilentAnswer = q => { if (q.Contains("COPIA DI COMPATIBILITA' JELLYFIN") && q.Contains("Dettagli")) planShown = f.Details.Text; return true; };
                f.WorkCompleted += kind =>
                {
                    try
                    {
                        if (kind == "analisi")
                        {
                            if (!f.SelectTitleByName("00001.mpls")) { fail = "titolo non selezionabile"; f.Close(); return; }
                            status = f.Titles.SelectedItems[0].SubItems[4].Text;
                            f.TxtDest.Text = dest;
                            f.StartJob();   // Archivio, opzione non scelta: deve fermarsi subito
                            blockedNoJob = !f.IsBusy && msgs.Any(m => m.StartsWith("ERRORE") && m.Contains("RICAVATO"));
                            f.RbJellyfin.Checked = true;
                            f.StartJob();
                            if (!f.IsBusy) { fail = "job Jellyfin non avviato: " + string.Join(" | ", msgs.ToArray()); f.Close(); }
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
            Eq("DV ricavato: archivio bloccato", status, "stato del titolo nell'elenco");
            Ok(blockedNoJob, "archivio con DV ricavato bloccato prima di avviare il job: " + string.Join(" | ", msgs.ToArray()));
            Ok(planShown != null && planShown.Contains("COPIATO SENZA RICODIFICA") && planShown.Contains("ESCLUSO") && planShown.Contains("LIMITI"), "piano mostrato e confermato prima dell'avvio");
            Ok(result != null && result.Status == "Verificato" && result.Published && result.FinalPath.EndsWith(" - Jellyfin.mkv"), "copia Jellyfin dalla UI: " + (result == null ? "nessun esito" : Reasons(result)));
            Ok(Directory.GetFiles(dest, "*.mkv").Length == 1, "solo la copia di compatibilita' (l'archivio non e' stato creato)");
        }

        static void T_SmokeExe(string name)
        {
            string d = Dir(name);
            string exe = Path.Combine(BuildDir, "BluRayRemuxStudio.exe"), outf = Path.Combine(d, "smoke.txt"), cfg = Path.Combine(d, "settings.json");
            ProcessStartInfo psi = new ProcessStartInfo(exe, "--settings \"" + cfg + "\" --smoke-test \"" + outf + "\"") { UseShellExecute = false };
            Process p = Process.Start(psi);
            Ok(p.WaitForExit(60000), "l'exe deve chiudersi entro 60 s");
            Eq(0, p.ExitCode, "codice di uscita");
            string txt = File.ReadAllText(outf);
            Ok(txt.StartsWith("SMOKE OK") && txt.Contains("visibile=True"), "esito smoke: " + txt);
            Ok(txt.Contains("64bit=True") && txt.Contains("ac3_default_spenta=True"), "exe a 64 bit, opzione AC-3 spenta di default: " + txt);
            string ffd = Path.Combine(BuildDir, "ffmpeg");
            if (Directory.Exists(ffd)) Ok(txt.Contains("librerie_ac3=OK " + ffd), "l'exe carica le DLL dalla cartella ffmpeg accanto a se': " + txt);
            else Ok(txt.Contains("librerie_ac3=NO"), "senza cartella ffmpeg: librerie non disponibili: " + txt);
            Ok(!File.Exists(cfg), "l'apertura non scrive impostazioni");
        }

        // -------------------------------------------------------------- main
        [STAThread]
        public static int Main(string[] args)
        {
            Environment.SetEnvironmentVariable("PATH", "");   // nessun programma raggiungibile dal PATH
            if (args.Length == 2 && args[0] == "--coda-figlio") return QueueChild(args[1]);
            // --parte i/n: esegue solo una parte dei test, per lanciare piu' processi insieme senza dipendenze tra loro
            int part = 0, parts = 1;
            for (int i = 0; i + 1 < args.Length; i++) if (args[i] == "--parte") { string[] f = args[i + 1].Split('/'); part = int.Parse(f[0]) - 1; parts = int.Parse(f[1]); }
            string only = null; bool keep = false;
            for (int i = 0; i < args.Length; i++) { if (args[i] == "--only" && i + 1 < args.Length) only = args[++i]; if (args[i] == "--keep") keep = true; if (args[i] == "--ffmpeg-utente" && i + 1 < args.Length) FfLib.UserDir = args[++i]; }
            BuildDir = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ".."));
            string auto = Path.GetFullPath(Path.Combine(BuildDir, "..", ".."));
            SrcDir = Path.Combine(auto, "src");
            bool kit = args.Contains("--kit") || !Directory.Exists(SrcDir);   // kit di collaudo su Windows pulito: niente sorgenti, lavoro nella cartella temporanea dell'utente
            if (args.Contains("--kit")) SrcDir = Path.Combine(BuildDir, "_nessun_sorgente_");
            Work = kit ? Path.Combine(Path.GetTempPath(), "BrsAutoTests") : Path.Combine(auto, "tests", "_work");
            if (kit) Console.WriteLine("Modalita' kit: cartella di lavoro " + Work);
            RunDir = Path.Combine(Work, "run-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Process.GetCurrentProcess().Id);
            Directory.CreateDirectory(RunDir);
            Application.EnableVisualStyles();

            var tests = new List<KeyValuePair<string, Action<string>>>
            {
                Kv("sps-hevc-vui", T_SpsParser),
                Kv("analisi-titoli-manuale", T_Analysis),
                Kv("remux-uhd-dv-p7-fel", T_UhdP7),
                Kv("remux-dv-p8-eac3-lpcm", T_P8Eac3Lpcm),
                Kv("hevc-nal-a-cavallo-pes", T_HevcSplitPes),
                Kv("hevc-nal-a-cavallo-pes-seconda-clip", T_HevcLateSplit),
                Kv("hevc-nal-troncato-eof", T_HevcRealTruncation),
                Kv("hevc-marcatore-eos-eof", T_HevcTerminalEos),
                Kv("hevc-tempi-pes", T_HevcSplitTiming),
                Kv("hevc-probe-finestra", T_HevcProbeWindow),
                Kv("hevc-pes-estratto-rifiutato", T_HevcSplitExcerptRejected),
                Kv("lpcm-pgs-prima-di-in", T_TimedBeforeIn),
                Kv("lpcm-pgs-senza-pts", T_TimedMissingPts),
                Kv("lpcm-pgs-fuori-in", T_TimedBeforeWindow),
                Kv("estratto-lpcm-pgs-ritagliati", T_TimedExcerpt),
                Kv("ui-lpcm-pgs-prima-di-in", n => UiArchiveFlow(n, new FxOptions { Kind = "p8", AudioLead = 360, PgsFirstTime = -180 })),
                Kv("remux-avc-ac3-pgs", T_Avc),
                Kv("audio-prima-di-in", T_AudioBeforeIn),
                Kv("audio-primo-pes-senza-pts", T_AudioNoPtsStart),
                Kv("estratto-audio-prima-di-in", T_ExcerptAudioBeforeIn),
                Kv("blocco-cifrato", n => Blocked(n, new FxOptions { Kind = "p7", Encrypted = true }, "cifrat")),
                Kv("blocco-clip-parziali", n => Blocked(n, new FxOptions { Kind = "avc", ClpiWider = true }, "usate solo in parte")),
                Kv("blocco-multiangolo", n => Blocked(n, new FxOptions { Kind = "avc", MultiAngle = true }, "multi-angolo")),
                Kv("blocco-vc1", n => Blocked(n, new FxOptions { Kind = "avc", Vc1 = true }, "VC-1")),
                Kv("blocco-lpcm-multicanale", n => Blocked(n, new FxOptions { Kind = "p8", Lpcm51 = true }, "solo stereo")),
                Kv("blocco-sottotitoli-testo", n => Blocked(n, new FxOptions { Kind = "avc", TextSub = true }, "solo PGS")),
                Kv("dv-ricavato-non-verificabile", T_DvDerived),
                Kv("blocco-dv-p8-senza-descrittore", n => Blocked(n, new FxOptions { Kind = "p8", NoDovi = true }, "descrittore DOVI assente")),
                Kv("estratto-taglio-su-keyframe", T_Excerpt),
                Kv("estratto-inizio-a-meta", T_ExcerptStart),
                Kv("compatibilita-jellyfin", T_Jellyfin),
                Kv("blocco-hevc-senza-aud", n => Blocked(n, new FxOptions { Kind = "p7", NoAud = true }, "AUD")),
                Kv("rifiuto-el-mancante", n => Blocked(n, new FxOptions { Kind = "p7", SkipLastEl = true }, "non accoppiate", false)),
                Kv("rifiuto-pacchetto-perso", n => Blocked(n, new FxOptions { Kind = "p7", DropVideoPacket = true }, "continuita'", false)),
                Kv("mutazione-frame-video", n => Mutation(n, new FxOptions { Kind = "p7" }, OnNth(1, 40, data =>
                {
                    // altera un byte della slice del base layer (NAL tipo 1 o 19)
                    byte[] x = (byte[])data.Clone();
                    for (int p = 0; p < x.Length;) { int len = (x[p] << 24) | (x[p + 1] << 16) | (x[p + 2] << 8) | x[p + 3]; int ty = (x[p + 4] >> 1) & 0x3F; if (ty == 1 || ty == 19) { x[p + 4 + len / 2] ^= 0x20; break; } p += 4 + len; }
                    return x;
                }), "base layer")),
                Kv("mutazione-rpu-rimossa", n => Mutation(n, new FxOptions { Kind = "p7" }, OnNth(1, 41, data =>
                {
                    // rimuove l'ultimo NAL (RPU) dal blocco
                    int p = 0, last = 0;
                    while (p < data.Length) { last = p; int len = (data[p] << 24) | (data[p + 1] << 16) | (data[p + 2] << 8) | data[p + 3]; p += 4 + len; }
                    return data.Take(last).ToArray();
                }), "RPU")),
                Kv("mutazione-audio", n => Mutation(n, new FxOptions { Kind = "p7" }, OnNth(2, 100, data => { byte[] x = (byte[])data.Clone(); x[10] ^= 0x01; return x; }), "Payload")),
                Kv("mutazione-frame-scartato", n => { int k = 0; Mutation(n, new FxOptions { Kind = "avc" }, (tr, seq, data) => tr == 3 && ++k == 2 ? new byte[0] : data, "Payload"); }),
                Kv("pmt-su-piu-pacchetti", T_BigPmt),
                Kv("duplicato-identico-ammesso", n => FullRemux(new FxOptions { Kind = "p7", DupVideoPacket = 1 }, n, (ex, ot, f, r) => CheckVideoHashes(ex, ot[1]))),
                Kv("duplicato-diverso-rifiutato", n => Blocked(n, new FxOptions { Kind = "p7", DupVideoPacket = -1 }, "continuita'", false)),
                Kv("core-ac3-dopo-lettura-iniziale", n => Blocked(n, new FxOptions { Kind = "p7", CoreOnlySecondClip = true }, "non assegnati", false)),
                Kv("nessuna-sovrascrittura", T_NoOverwrite),
                Kv("destinazioni-rifiutate", T_DestChecks),
                Kv("annullamento", T_Cancel),
                Kv("percorsi-unicode-e-spazi", T_UnicodePaths),
                Kv("destinazione-non-scrivibile", T_ReadOnlyDest),
                Kv("disco-pieno-durante-scrittura", T_DiskFull),
                Kv("mkv-oltre-4gb", T_Over4GB),
                Kv("cartella-dati-utente-standard", T_DataDirFallback),
                Kv("destinazione-fat32-oltre-4gb", T_Fat32Dest),
                Kv("pacchetto-senza-percorsi-locali", T_NoLocalPaths),
                Kv("mkv-troncato-o-alterato", T_TruncatedMkv),
                Kv("autonomia-statica", T_StaticAutonomy),
                Kv("ui-flusso-completo", T_UiFlow),
                Kv("ui-modalita-archivio-jellyfin", T_UiModes),
                Kv("ac3-idoneita", T_Ac3Option),
                Kv("ac3-librerie-assenti", T_Ac3NoLibs),
                Kv("ac3-con-e-senza-opzione", T_Ac3Job),
                Kv("ac3-conversione-fallita", T_Ac3Fail),
                Kv("ac3-dalla-finestra", T_Ac3Ui),
                Kv("ac3-jellyfin", T_Ac3Jellyfin),
                Kv("ac3-dv-ricavato", T_Ac3DerivedDv),
                Kv("ac3-dts-non-decodificabile", T_Ac3BadDts),
                Kv("ac3-dll-sostituite", T_Ac3UserDlls),
                Kv("copia-nas-report-conversione", T_CopyArchive),
                Kv("copia-nas-dimensione-contenuto", T_CopyMismatch),
                Kv("copia-nas-report-rifiutati", T_CopyReportsRejected),
                Kv("copia-nas-progresso-annulla", T_CopyCancelProgress),
                Kv("copia-nas-finestra-archivio-dv", T_CopyFromUi),
                Kv("copia-nas-exe-portatile", T_CopyExe),
                Kv("copia-nas-nomi-report-lunghi", T_CopyReportName),
                Kv("exe-apertura-smoke", T_SmokeExe),
            };
            tests.AddRange(ConvTests());
            tests.AddRange(QueueTests());
            int index = 0;
            foreach (var t in tests)
            {
                if (index++ % parts != part) continue;
                if (only != null && !only.Split(',').Contains(t.Key)) continue;
                Stopwatch sw = Stopwatch.StartNew();
                string err = null, skip = null;
                try { t.Value(t.Key); }
                catch (TestSkipped ex) { skip = ex.Message; }
                catch (Exception ex) { err = ex is TestFailed ? ex.Message : ex.ToString(); }
                sw.Stop();
                string outcome = skip != null ? "SKIP" : err == null ? "PASS" : "FAIL";
                if (skip != null) Skipped++; else if (err == null) Pass++; else Fail++;
                Console.WriteLine(outcome + " " + t.Key + " (" + sw.ElapsedMilliseconds + " ms)" + (skip != null ? "\n     " + skip : err == null ? "" : "\n     " + err));
                Results.Add(new Dictionary<string, object> { { "Test", t.Key }, { "Esito", outcome }, { "Ms", sw.ElapsedMilliseconds }, { "Dettaglio", err ?? skip ?? "" } });
            }
            Console.WriteLine();
            Console.WriteLine("Totale " + (Pass + Fail + Skipped) + ": " + Pass + " PASS, " + Fail + " FAIL, " + Skipped + " SKIP (saltati: NON contano come superati)");
            Dictionary<string, object> sum = new Dictionary<string, object> { { "Data", DateTime.Now.ToString("s") }, { "Build", BuildDir }, { "Totale", Pass + Fail + Skipped }, { "Pass", Pass }, { "Fail", Fail }, { "Skip", Skipped }, { "Test", Results } };
            File.WriteAllText(Path.Combine(Work, parts > 1 ? "ultimo-risultati-" + (part + 1) + "-di-" + parts + ".json" : "ultimo-risultati.json"), Json.Write(sum), new UTF8Encoding(true));
            if (!keep && Fail == 0) { try { Directory.Delete(RunDir, true); } catch { } }
            return Fail == 0 ? 0 : 1;
        }

        static KeyValuePair<string, Action<string>> Kv(string n, Action<string> a) { return new KeyValuePair<string, Action<string>>(n, a); }

        // Altera solo l'n-esimo frame (1 = primo) della traccia indicata.
        static Func<int, long, byte[], byte[]> OnNth(int track, int nth, Func<byte[], byte[]> f)
        {
            int n = 0;
            return (tr, seq, data) => { if (tr != track) return data; n++; return n == nth ? f(data) : data; };
        }
    }
}

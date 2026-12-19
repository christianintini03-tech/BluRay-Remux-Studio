// Interfaccia verso le DLL FFmpeg LGPL integrate (cartella "ffmpeg" accanto all'eseguibile), usata SOLO per la traccia
// italiana Dolby Digital AC-3 di compatibilita' (opzione esplicita, disattivata di default). Nessun programma esterno:
// prima di qualsiasi chiamata le DLL vengono confrontate con le impronte SHA-256 qui sotto e caricate per percorso completo.
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Brs
{
    public static class FfLib
    {
        public const string Revision = "n9.1-53-gc00b149001";
        public const string SourceCommit = "c00b149001ce32c6d544fce85e8718ed5669afc8";
        // DLL UFFICIALI del pacchetto: build minima solo audio (ricetta autonomo\ffmpeg-audio\ricetta, LGPL 2.1+),
        // in ordine di caricamento (dipendenze prima), con le impronte SHA-256 della build riproducibile.
        public static readonly string[][] Dlls = {
            new[] { "avutil-61.dll", "c851360e18988af40bc96424c7ba99b014f30cd537f14ff4de2749a9da7ec81a" },
            new[] { "swresample-7.dll", "831879165eacae1f7940752a9100c3b3b94fda847c811f3e9b42775ce13679cc" },
            new[] { "avcodec-63.dll", "79c704ff155fe81b98897c0392941de633edfd58dde2e2cf26163e3e83ea75ab" },
            new[] { "avfilter-12.dll", "ba71d61fa82e7dc29c1cbdd297cdd3e175eee9fb62ba46a94ce8684ce9992865" },
        };
        // ABI: le DLL sostituite dall'utente devono avere gli stessi nomi e le stesse versioni maggiori (FFmpeg mantiene
        // l'ABI all'interno di una versione maggiore). Ordine: avutil, swresample, avcodec, avfilter.
        public static readonly int[] AbiMajor = { 61, 7, 63, 12 };
        public static string AbiText { get { string s = ""; for (int i = 0; i < Dlls.Length; i++) s += (i > 0 ? ", " : "") + Dlls[i][0] + " maggiore " + AbiMajor[i]; return s; } }
        public static readonly string[] Decoders = { "dca", "ac3" }, Encoders = { "ac3" }, Filters = { "abuffer", "abuffersink", "aformat", "aresample" };

        static readonly object gate = new object();
        static bool tried, ok;
        static string why = "", dir = "", version = "", license = "", config = "";
        static List<string> userHashes = new List<string>();
        public static string Dir { get { return dir; } }
        public static string Version { get { return version; } }
        public static string License { get { return license; } }
        public static string Configuration { get { return config; } }
        // Percorso ESPLICITO di DLL sostituite dall'utente (impostazioni o --ffmpeg-utente). Mai cercato nel PATH.
        // Vale per tutto il processo: cambiarlo richiede di riavviare il programma.
        public static string UserDir;
        public static bool UsingUserDlls { get { return !string.IsNullOrEmpty(UserDir); } }
        // Avviso da riportare in ogni report quando si usano DLL dell'utente (vuoto con quelle ufficiali).
        public static string UserWarning
        {
            get
            {
                if (!UsingUserDlls) return "";
                return "Librerie FFmpeg SOSTITUITE DALL'UTENTE (" + UserDir + "), non quelle ufficiali del pacchetto: impronte non verificate" +
                    (userHashes.Count > 0 ? " [" + string.Join("; ", userHashes.ToArray()) + "]" : "") +
                    (version.Length > 0 ? ", versione " + version + ", licenza " + license : "") +
                    ". La conversione e la sua verifica usano i decodificatori di queste DLL.";
            }
        }
        // Hook di test: cartella alternativa (o inesistente) al posto di <exe>\ffmpeg.
        public static string TestDirOverride;

        public static string Candidate()
        {
            if (TestDirOverride != null) return TestDirOverride;
            if (UsingUserDlls) return UserDir;
            string b = AppDomain.CurrentDomain.BaseDirectory;
            string a = Path.Combine(b, "ffmpeg");
            if (Directory.Exists(a)) return a;
            string p = Path.Combine(Path.GetDirectoryName(b.TrimEnd('\\')) ?? b, "ffmpeg");   // tests\ e strumenti\ della build
            return Directory.Exists(p) ? p : a;
        }

        // Verifica e carica le DLL una sola volta per processo. Restituisce false con il motivo se non utilizzabili.
        public static bool Ensure(out string reason)
        {
            lock (gate)
            {
                if (!tried)
                {
                    tried = true;
                    try { ok = Load(out why); }
                    catch (Exception ex) { ok = false; why = "Librerie FFmpeg non utilizzabili: " + ex.Message; }
                }
                reason = why;
                return ok;
            }
        }

        static bool presentDone, presentOk; static string presentWhy = "";
        // Solo verifica dei file (impronte per le DLL ufficiali), senza caricare: per mostrare in anticipo se l'opzione e' disponibile.
        public static bool Present(out string reason)
        {
            lock (gate)
            {
                if (tried) { reason = why; return ok; }
                if (!presentDone) { presentOk = CheckFiles(Candidate(), out presentWhy); presentDone = true; }
                reason = presentWhy; return presentOk;
            }
        }
        public static void ResetForTests() { lock (gate) { tried = ok = presentDone = presentOk = false; why = presentWhy = ""; userHashes.Clear(); } }

        static bool CheckFiles(string d, out string reason)
        {
            string what = UsingUserDlls && TestDirOverride == null ? "DLL FFmpeg sostituite dall'utente" : "Librerie FFmpeg LGPL";
            if (UsingUserDlls && TestDirOverride == null && !Path.IsPathRooted(d)) { reason = "Percorso delle DLL FFmpeg sostituite non assoluto: " + d + " (serve un percorso completo; il PATH non viene mai usato)"; return false; }
            if (!Directory.Exists(d)) { reason = what + " non presenti (cartella attesa: " + d + "): la traccia AC-3 di compatibilita' non e' disponibile in questa installazione."; return false; }
            foreach (string[] x in Dlls)
            {
                string f = Path.Combine(d, x[0]);
                if (!File.Exists(f)) { reason = (UsingUserDlls ? "DLL sostituita mancante: " : "Libreria FFmpeg mancante: ") + f; return false; }
                if (UsingUserDlls && TestDirOverride == null) continue;   // percorso dell'utente: nessuna impronta imposta
                string h = Sha(f);
                if (h != x[1]) { reason = "Libreria FFmpeg diversa da quella ufficiale del pacchetto: " + f + " (SHA-256 " + h + ", atteso " + x[1] + "). Per usare DLL modificate indicare esplicitamente la loro cartella (opzione «DLL FFmpeg sostituite»)."; return false; }
            }
            reason = "";
            return true;
        }

        const uint LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR = 0x100, LOAD_LIBRARY_SEARCH_SYSTEM32 = 0x800;

        static bool Load(out string reason)
        {
            if (!Environment.Is64BitProcess) { reason = "Le librerie FFmpeg integrate sono a 64 bit: il programma deve girare come processo a 64 bit (Windows x64)."; return false; }
            string d = Candidate();
            bool user = UsingUserDlls && TestDirOverride == null;
            if (!CheckFiles(d, out reason)) return false;
            if (user) foreach (string[] x in Dlls) userHashes.Add(x[0] + " " + Sha(Path.Combine(d, x[0])));
            foreach (string[] x in Dlls)
            {
                string f = Path.Combine(d, x[0]);
                // percorso completo; le dipendenze si cercano SOLO nella stessa cartella e in System32 (mai PATH o cartella corrente)
                if (Ff.LoadLibraryEx(f, IntPtr.Zero, LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32) == IntPtr.Zero)
                { reason = "Caricamento non riuscito: " + f + " (errore Windows " + Marshal.GetLastWin32Error() + (user ? "; dipendenze cercate solo in quella cartella e in System32" : "") + ")"; return false; }
            }
            // da qui le funzioni importate si risolvono sui moduli appena caricati (stesso nome di file)
            dir = d;
            Ff.av_log_set_level(-8);   // AV_LOG_QUIET: nessuna scrittura su console; gli errori arrivano come codici di ritorno
            version = Ff.Str(Ff.av_version_info()); license = Ff.Str(Ff.avcodec_license()); config = Ff.Str(Ff.avcodec_configuration());
            uint[] v = { Ff.avutil_version(), Ff.swresample_version(), Ff.avcodec_version(), Ff.avfilter_version() };
            for (int i = 0; i < 4; i++)
                if ((int)(v[i] >> 16) != AbiMajor[i]) { reason = "ABI non compatibile: " + Dlls[i][0] + " dichiara la versione " + (v[i] >> 16) + "." + ((v[i] >> 8) & 0xFF) + ", serve la maggiore " + AbiMajor[i]; return false; }
            if (!user)
            {
                if (!version.StartsWith(Revision)) { reason = "Revisione FFmpeg inattesa: " + version + " (attesa " + Revision + ")"; return false; }
                if (!license.StartsWith("LGPL")) { reason = "Licenza FFmpeg inattesa: " + license; return false; }
            }
            foreach (string c in Decoders) if (Ff.avcodec_find_decoder_by_name(c) == IntPtr.Zero) { reason = "Decodificatore '" + c + "' assente nelle librerie " + d; return false; }
            foreach (string c in Encoders) if (Ff.avcodec_find_encoder_by_name(c) == IntPtr.Zero) { reason = "Codificatore '" + c + "' assente nelle librerie " + d; return false; }
            foreach (string c in Filters) if (Ff.avfilter_get_by_name(c) == IntPtr.Zero) { reason = "Filtro '" + c + "' assente nelle librerie " + d; return false; }
            reason = "";
            return true;
        }

        public static string Sha(string f) { using (SHA256 h = SHA256.Create()) using (FileStream s = File.OpenRead(f)) return Hex.Of(h.ComputeHash(s)); }
    }

    public static class Ff
    {
        const string AVCODEC = "avcodec-63.dll", AVUTIL = "avutil-61.dll", AVFILTER = "avfilter-12.dll", SWRESAMPLE = "swresample-7.dll";
        public const int EAGAIN = -11, EOF = -541478725;
        public const long NOPTS = long.MinValue;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern IntPtr LoadLibrary(string path);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern IntPtr LoadLibraryEx(string path, IntPtr file, uint flags);
        [DllImport(AVUTIL, CallingConvention = CallingConvention.Cdecl)] public static extern uint avutil_version();
        [DllImport(SWRESAMPLE, CallingConvention = CallingConvention.Cdecl)] public static extern uint swresample_version();
        [DllImport(AVCODEC, CallingConvention = CallingConvention.Cdecl)] public static extern uint avcodec_version();
        [DllImport(AVFILTER, CallingConvention = CallingConvention.Cdecl)] public static extern uint avfilter_version();

        [DllImport(AVUTIL, CallingConvention = CallingConvention.Cdecl)] public static extern IntPtr av_version_info();
        [DllImport(AVUTIL, CallingConvention = CallingConvention.Cdecl)] public static extern void av_log_set_level(int level);
        [DllImport(AVUTIL, CallingConvention = CallingConvention.Cdecl)] public static extern int av_strerror(int err, StringBuilder buf, UIntPtr size);
        [DllImport(AVUTIL, CallingConvention = CallingConvention.Cdecl)] public static extern int av_opt_set(IntPtr obj, string name, string val, int flags);
        [DllImport(AVUTIL, CallingConvention = CallingConvention.Cdecl)] public static extern int av_opt_set_int(IntPtr obj, string name, long val, int flags);
        [DllImport(AVUTIL, CallingConvention = CallingConvention.Cdecl)] public static extern int av_opt_get(IntPtr obj, string name, int flags, out IntPtr outVal);
        [DllImport(AVUTIL, CallingConvention = CallingConvention.Cdecl)] public static extern void av_free(IntPtr p);
        [DllImport(AVUTIL, CallingConvention = CallingConvention.Cdecl)] public static extern IntPtr av_frame_alloc();
        [DllImport(AVUTIL, CallingConvention = CallingConvention.Cdecl)] public static extern void av_frame_free(ref IntPtr f);
        [DllImport(AVUTIL, CallingConvention = CallingConvention.Cdecl)] public static extern void av_frame_unref(IntPtr f);
        [DllImport(AVUTIL, CallingConvention = CallingConvention.Cdecl)] public static extern IntPtr av_get_sample_fmt_name(int fmt);

        [DllImport(AVCODEC, CallingConvention = CallingConvention.Cdecl)] public static extern IntPtr avcodec_license();
        [DllImport(AVCODEC, CallingConvention = CallingConvention.Cdecl)] public static extern IntPtr avcodec_configuration();
        [DllImport(AVCODEC, CallingConvention = CallingConvention.Cdecl)] public static extern IntPtr avcodec_find_decoder_by_name(string name);
        [DllImport(AVCODEC, CallingConvention = CallingConvention.Cdecl)] public static extern IntPtr avcodec_find_encoder_by_name(string name);
        [DllImport(AVCODEC, CallingConvention = CallingConvention.Cdecl)] public static extern IntPtr avcodec_alloc_context3(IntPtr codec);
        [DllImport(AVCODEC, CallingConvention = CallingConvention.Cdecl)] public static extern void avcodec_free_context(ref IntPtr ctx);
        [DllImport(AVCODEC, CallingConvention = CallingConvention.Cdecl)] public static extern int avcodec_open2(IntPtr ctx, IntPtr codec, IntPtr opts);
        [DllImport(AVCODEC, CallingConvention = CallingConvention.Cdecl)] public static extern int avcodec_send_packet(IntPtr ctx, IntPtr pkt);
        [DllImport(AVCODEC, CallingConvention = CallingConvention.Cdecl)] public static extern int avcodec_receive_frame(IntPtr ctx, IntPtr frame);
        [DllImport(AVCODEC, CallingConvention = CallingConvention.Cdecl)] public static extern int avcodec_send_frame(IntPtr ctx, IntPtr frame);
        [DllImport(AVCODEC, CallingConvention = CallingConvention.Cdecl)] public static extern int avcodec_receive_packet(IntPtr ctx, IntPtr pkt);
        [DllImport(AVCODEC, CallingConvention = CallingConvention.Cdecl)] public static extern IntPtr av_packet_alloc();
        [DllImport(AVCODEC, CallingConvention = CallingConvention.Cdecl)] public static extern void av_packet_free(ref IntPtr pkt);
        [DllImport(AVCODEC, CallingConvention = CallingConvention.Cdecl)] public static extern int av_new_packet(IntPtr pkt, int size);
        [DllImport(AVCODEC, CallingConvention = CallingConvention.Cdecl)] public static extern void av_packet_unref(IntPtr pkt);
        [DllImport(AVCODEC, CallingConvention = CallingConvention.Cdecl)] public static extern IntPtr avcodec_parameters_alloc();
        [DllImport(AVCODEC, CallingConvention = CallingConvention.Cdecl)] public static extern void avcodec_parameters_free(ref IntPtr par);
        [DllImport(AVCODEC, CallingConvention = CallingConvention.Cdecl)] public static extern int avcodec_parameters_from_context(IntPtr par, IntPtr ctx);
        [DllImport(AVCODEC, CallingConvention = CallingConvention.Cdecl)] public static extern int avcodec_parameters_to_context(IntPtr ctx, IntPtr par);

        [DllImport(AVFILTER, CallingConvention = CallingConvention.Cdecl)] public static extern IntPtr avfilter_graph_alloc();
        [DllImport(AVFILTER, CallingConvention = CallingConvention.Cdecl)] public static extern void avfilter_graph_free(ref IntPtr g);
        [DllImport(AVFILTER, CallingConvention = CallingConvention.Cdecl)] public static extern IntPtr avfilter_get_by_name(string name);
        [DllImport(AVFILTER, CallingConvention = CallingConvention.Cdecl)] public static extern int avfilter_graph_create_filter(out IntPtr ctx, IntPtr filt, string name, string args, IntPtr opaque, IntPtr graph);
        [DllImport(AVFILTER, CallingConvention = CallingConvention.Cdecl)] public static extern int avfilter_link(IntPtr src, uint srcpad, IntPtr dst, uint dstpad);
        [DllImport(AVFILTER, CallingConvention = CallingConvention.Cdecl)] public static extern int avfilter_graph_config(IntPtr g, IntPtr log);
        [DllImport(AVFILTER, CallingConvention = CallingConvention.Cdecl)] public static extern int av_buffersrc_add_frame(IntPtr ctx, IntPtr frame);
        [DllImport(AVFILTER, CallingConvention = CallingConvention.Cdecl)] public static extern int av_buffersink_get_frame(IntPtr ctx, IntPtr frame);
        [DllImport(AVFILTER, CallingConvention = CallingConvention.Cdecl)] public static extern void av_buffersink_set_frame_size(IntPtr ctx, uint size);

        // Offset dei campi usati (FFmpeg n9.1-53-gc00b149001, header libavcodec/packet.h e libavutil/frame.h della build).
        public const int PKT_PTS = 8, PKT_DATA = 24, PKT_SIZE = 32;
        public const int FRAME_DATA = 0, FRAME_NB_SAMPLES = 112, FRAME_FORMAT = 116;
        public const int PAR_FORMAT = 44, PAR_CH_NB = 132, PAR_SAMPLE_RATE = 152, FMT_FLTP = 8;   // AVCodecParameters (codec_par.h), AVSampleFormat (samplefmt.h)

        public static string Str(IntPtr p) { return p == IntPtr.Zero ? "" : Marshal.PtrToStringAnsi(p); }
        public static string Err(int r) { StringBuilder b = new StringBuilder(256); av_strerror(r, b, (UIntPtr)256); return b.ToString() + " (" + r + ")"; }
        public static void Ok(int r, string what) { if (r < 0) throw new InvalidOperationException(what + ": " + Err(r)); }
        public static string OptGet(IntPtr obj, string name)
        {
            IntPtr v; int r = av_opt_get(obj, name, 0, out v); if (r < 0) return "?" + Err(r);
            string s = Str(v); av_free(v); return s;
        }
    }

    // Grafo audio: abuffer -> aformat(fltp, 48 kHz) -> abuffersink (opzionalmente a blocchi di frameSize campioni).
    public class FfGraph : IDisposable
    {
        public IntPtr G, Src, Sink;
        public FfGraph(string sampleFmt, string layout, int rate, int frameSize)
        {
            G = Ff.avfilter_graph_alloc();
            IntPtr f;
            Ff.Ok(Ff.avfilter_graph_create_filter(out Src, Ff.avfilter_get_by_name("abuffer"), "in", "time_base=1/" + rate + ":sample_rate=" + rate + ":sample_fmt=" + sampleFmt + ":channel_layout=" + layout, IntPtr.Zero, G), "abuffer");
            Ff.Ok(Ff.avfilter_graph_create_filter(out f, Ff.avfilter_get_by_name("aformat"), "fmt", "sample_fmts=fltp:sample_rates=" + rate, IntPtr.Zero, G), "aformat");
            Ff.Ok(Ff.avfilter_graph_create_filter(out Sink, Ff.avfilter_get_by_name("abuffersink"), "out", null, IntPtr.Zero, G), "abuffersink");
            Ff.Ok(Ff.avfilter_link(Src, 0, f, 0), "link 1"); Ff.Ok(Ff.avfilter_link(f, 0, Sink, 0), "link 2");
            Ff.Ok(Ff.avfilter_graph_config(G, IntPtr.Zero), "graph config");
            if (frameSize > 0) Ff.av_buffersink_set_frame_size(Sink, (uint)frameSize);
        }
        public void Dispose() { if (G != IntPtr.Zero) Ff.avfilter_graph_free(ref G); }
    }

    // PCM float per canale, con il campione iniziale (a 48 kHz) sulla linea temporale del file.
    public class Pcm
    {
        public long Start; public List<float>[] Ch;
        public Pcm(int n) { Ch = new List<float>[n]; for (int i = 0; i < n; i++) Ch[i] = new List<float>(1 << 20); }
        public long Count { get { return Ch[0].Count; } }
        public void Append(IntPtr frame, int channels)
        {
            int n = Marshal.ReadInt32(frame, Ff.FRAME_NB_SAMPLES);
            float[] buf = new float[n];
            for (int c = 0; c < channels; c++) { IntPtr p = Marshal.ReadIntPtr(frame, Ff.FRAME_DATA + 8 * c); Marshal.Copy(p, buf, 0, n); Ch[c].AddRange(buf); }
        }
        public float At(int c, long absSample) { long i = absSample - Start; return i < 0 || i >= Ch[c].Count ? 0f : Ch[c][(int)i]; }
    }
}

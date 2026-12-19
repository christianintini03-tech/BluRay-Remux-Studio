// Generatore del DTS 5.1 di prova usato dalla suite (tests\fixtures\dts51-chirp-7s.bin). Serve un FFmpeg COMPLETO
// (codificatore DTS "dca" e filtro "aevalsrc"), che le DLL minime ufficiali NON contengono: si esegue con
//   BrsDiagnosi.exe --ffmpeg-utente <cartella FFmpeg completo> genera-dts-prova <file>
// Formato del file: per ogni frame, lunghezza Int32 little-endian seguita dai byte del frame DTS.
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using Brs;

namespace BrsDiag
{
    public static class DtsProva
    {
        public static int Run(string[] args)
        {
            if (args.Length < 2) { Console.WriteLine("Uso: BrsDiagnosi.exe --ffmpeg-utente <cartella> genera-dts-prova <file> [secondi]"); return 2; }
            double sec = args.Length > 2 ? double.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture) : 7.2;
            if (File.Exists(args[1])) { Console.WriteLine("Il file esiste gia': nessuna sovrascrittura (" + args[1] + ")"); return 3; }
            List<byte[]> f = Synth(sec);
            using (FileStream s = new FileStream(args[1], FileMode.CreateNew))
            using (BinaryWriter w = new BinaryWriter(s)) foreach (byte[] b in f) { w.Write(b.Length); w.Write(b); }
            Console.WriteLine(f.Count + " frame DTS, FFmpeg " + FfLib.Version + " da " + FfLib.Dir + ", SHA-256 " + FfLib.Sha(args[1]));
            return 0;
        }

        // DTS 5.1(side) 48 kHz: FL, FR, FC, LFE, SL, SR con frequenze crescenti diverse (nessuna periodicita' comune).
        public static List<byte[]> Synth(double seconds)
        {
            string why;
            if (!FfLib.Ensure(out why)) throw new Exception("librerie FFmpeg non disponibili: " + why);
            string ex = "0.2*sin(2*PI*(200*t+30*t*t))|0.2*sin(2*PI*(330*t+25*t*t))|0.2*sin(2*PI*(470*t+20*t*t))|0.3*sin(2*PI*(30*t+3*t*t))|0.2*sin(2*PI*(610*t+35*t*t))|0.2*sin(2*PI*(760*t+15*t*t))";
            IntPtr g = Ff.avfilter_graph_alloc(), src, fmt, sink;
            Chk(Ff.avfilter_graph_create_filter(out src, Ff.avfilter_get_by_name("aevalsrc"), "src", "exprs=" + ex + ":channel_layout=5.1(side):sample_rate=48000:nb_samples=512:duration=" + seconds.ToString(System.Globalization.CultureInfo.InvariantCulture), IntPtr.Zero, g), "aevalsrc");
            Chk(Ff.avfilter_graph_create_filter(out fmt, Ff.avfilter_get_by_name("aformat"), "fmt", "sample_fmts=s32:sample_rates=48000", IntPtr.Zero, g), "aformat");
            Chk(Ff.avfilter_graph_create_filter(out sink, Ff.avfilter_get_by_name("abuffersink"), "out", null, IntPtr.Zero, g), "abuffersink");
            Chk(Ff.avfilter_link(src, 0, fmt, 0), "link"); Chk(Ff.avfilter_link(fmt, 0, sink, 0), "link");
            Chk(Ff.avfilter_graph_config(g, IntPtr.Zero), "config");
            Ff.av_buffersink_set_frame_size(sink, 512);
            IntPtr ec = Ff.avcodec_find_encoder_by_name("dca");
            if (ec == IntPtr.Zero) throw new Exception("codificatore DTS assente nelle DLL");
            IntPtr enc = Ff.avcodec_alloc_context3(ec);
            Chk(Ff.av_opt_set(enc, "strict", "experimental", 0), "strict");
            Chk(Ff.av_opt_set_int(enc, "ar", 48000, 0), "ar");
            Chk(Ff.av_opt_set(enc, "ch_layout", "5.1(side)", 0), "ch_layout");
            Chk(Ff.av_opt_set(enc, "time_base", "1/48000", 0), "time_base");
            IntPtr par = Ff.avcodec_parameters_alloc();
            Chk(Ff.avcodec_parameters_from_context(par, enc), "par");
            Marshal.WriteInt32(par, Ff.PAR_FORMAT, 2);   // AV_SAMPLE_FMT_S32
            Chk(Ff.avcodec_parameters_to_context(enc, par), "par");
            Ff.avcodec_parameters_free(ref par);
            Chk(Ff.avcodec_open2(enc, ec, IntPtr.Zero), "apertura codificatore DTS");
            IntPtr fr = Ff.av_frame_alloc(), pk = Ff.av_packet_alloc();
            List<byte[]> outp = new List<byte[]>();
            Action drainEnc = () =>
            {
                while (true)
                {
                    int r = Ff.avcodec_receive_packet(enc, pk);
                    if (r == Ff.EAGAIN || r == Ff.EOF) break;
                    Chk(r, "codifica DTS");
                    int n = Marshal.ReadInt32(pk, Ff.PKT_SIZE); byte[] b = new byte[n]; Marshal.Copy(Marshal.ReadIntPtr(pk, Ff.PKT_DATA), b, 0, n);
                    outp.Add(b); Ff.av_packet_unref(pk);
                }
            };
            while (true)
            {
                int r = Ff.av_buffersink_get_frame(sink, fr);
                if (r == Ff.EAGAIN || r == Ff.EOF) break;
                Chk(r, "aevalsrc");
                if (Marshal.ReadInt32(fr, Ff.FRAME_NB_SAMPLES) == 512) { Chk(Ff.avcodec_send_frame(enc, fr), "send"); drainEnc(); }
                Ff.av_frame_unref(fr);
            }
            Chk(Ff.avcodec_send_frame(enc, IntPtr.Zero), "flush"); drainEnc();
            Ff.av_frame_free(ref fr); Ff.av_packet_free(ref pk); Ff.avcodec_free_context(ref enc); Ff.avfilter_graph_free(ref g);
            if (outp.Count < 100 || outp[0].Length < 8 || outp[0][0] != 0x7F || outp[0][1] != 0xFE) throw new Exception("DTS di prova non valido (" + outp.Count + " frame)");
            return outp;
        }

        static void Chk(int r, string what) { if (r < 0) throw new Exception("FFmpeg " + what + ": " + Ff.Err(r)); }
    }
}

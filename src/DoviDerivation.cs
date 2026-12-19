// Configurazione Dolby Vision RICAVATA quando il disco non la dichiara (nessun descrittore DOVI 0xB0 nel PMT).
// Usata solo se TUTTE le condizioni osservabili tornano; il risultato e' sempre marcato Derived = true e la verifica
// lo riporta come "Ricavato, non verificabile" (mai Verificato).
//
// Fonti (consultate il 16/12/2026, vedi autonomo\RESOCONTO-AUTONOMO.md):
//  [P&L] Dolby Vision Profiles and Levels Specification, v1.5, 12 dicembre 2024 (Dolby Professional Support):
//        Tabella 1: profilo 7 = dvhe.07, BL 10-bit HEVC, BL:EL 1:1/4 per UHD, BL signal cross-compatibility ID 6;
//        ID 6 = "Ultra HD Blu-ray Disc HDR"; Tabella 2: VUI del BL profilo 7 = 0,9,16,9,2
//        (range, primarie, trasferimento, matrice, chroma location); Tabella 4: livelli (pixel rate massimo, larghezza massima).
//  [ISO] Dolby Vision Streams Within the ISO Base Media File Format, v2.8, 9 luglio 2026:
//        DOVIDecoderConfigurationRecord (24 byte), dv_version_major = 1, dv_version_minor = 0, box dvcC per profili <= 7,
//        dv_md_compression = 0 per profili <= 7; dual layer: rpu/el/bl_present_flag = 1.
//  [MKV] Matroska Block Additional Mapping: dvcC = 0x64766343 (profili 0-7), ExtraData = DOVIDecoderConfigurationRecord.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Brs
{
    public static class DoviDerivation
    {
        // [P&L] Tabella 4: livello, pixel rate massimo (pixel/s), larghezza massima del flusso decodificato.
        static readonly long[,] Levels = {
            { 1, 22118400, 1280 }, { 2, 27648000, 1280 }, { 3, 49766400, 1920 }, { 4, 62208000, 2560 },
            { 5, 124416000, 3840 }, { 6, 199065600, 3840 }, { 7, 248832000, 3840 }, { 8, 398131200, 3840 },
            { 9, 497664000, 3840 }, { 10, 995328000, 3840 }, { 11, 995328000, 7680 }, { 12, 1990656000, 7680 },
            { 13, 3981312000, 7680 } };

        // Frequenza dei fotogrammi dal codice STN del Blu-ray (numeratore/denominatore).
        public static bool FrameRate(int stnRate, out long num, out long den)
        {
            num = 0; den = 1;
            switch (stnRate)
            {
                case 1: num = 24000; den = 1001; return true;
                case 2: num = 24; return true;
                case 3: num = 25; return true;
                case 4: num = 30000; den = 1001; return true;
                case 6: num = 50; return true;
                case 7: num = 60000; den = 1001; return true;
            }
            return false;
        }

        // Livello minimo della Tabella 4 compatibile con larghezza e pixel rate del base layer.
        public static int LevelFor(int width, int height, long num, long den)
        {
            for (int i = 0; i < Levels.GetLength(0); i++)
            {
                // pixel rate <= massimo  <=>  w*h*num <= max*den (aritmetica intera, niente arrotondamenti)
                if (width <= Levels[i, 2] && (long)width * height * num <= Levels[i, 1] * den) return (int)Levels[i, 0];
            }
            return -1;
        }

        public static DoviConfig TryDerive(TrackPlan tp, ProbeResult pr, out string why)
        {
            why = "";
            List<string> basis = new List<string>();
            if (tp.Coding != 0x24) { why = "il video non e' HEVC"; return null; }
            if (tp.ElPid < 0) { why = "nessun flusso EL dichiarato: la derivazione e' prevista solo per il doppio strato dei Blu-ray UHD"; return null; }
            if (tp.ElStnDynamicRange != 2) { why = "la voce DV della playlist non dichiara Dolby Vision (dynamic_range " + tp.ElStnDynamicRange + ")"; return null; }
            basis.Add("OSSERVATO: la playlist (STN, voce tipo 4) dichiara un flusso enhancement layer Dolby Vision sul PID 0x" + tp.ElPid.ToString("x4") + " (dynamic_range 2)");
            PmtStream el = pr.Pmt.FirstOrDefault(x => x.Pid == tp.ElPid);
            if (el == null || el.StreamType != 0x24) { why = "EL assente dal PMT o non HEVC"; return null; }
            basis.Add("OSSERVATO: EL presente nel PMT come HEVC (stream type 0x24)");
            Packetizer pk; pr.Packetizers.TryGetValue(tp.Key, out pk);
            VideoPacketizer vp = pk as VideoPacketizer;
            if (vp == null || vp.SpsInfo == null) { why = "SPS del base layer non letto"; return null; }
            HevcSps s = vp.SpsInfo;
            if (!tp.HasRpu || vp.RpuNals == 0) { why = "nessuna RPU (NAL 62) osservata nel flusso"; return null; }
            basis.Add("OSSERVATO: RPU Dolby Vision (NAL 62) presenti nel flusso (" + vp.RpuNals + " nella lettura iniziale)");
            if (vp.ElAus == 0) { why = "nessuna access unit EL osservata"; return null; }
            basis.Add("OSSERVATO: access unit EL presenti e accoppiate al base layer (" + vp.ElAus + " nella lettura iniziale)");
            if (s.ProfileIdc != 2 || s.BitDepthLuma != 10) { why = "il base layer non e' HEVC Main10 a 10 bit (profile_idc " + s.ProfileIdc + ", " + s.BitDepthLuma + " bit)"; return null; }
            basis.Add("OSSERVATO: base layer HEVC Main10, 10 bit, " + s.Width + "x" + s.Height + " (SPS)");
            if (!s.VuiParsed || !s.ColourDescription || s.Primaries != 9 || s.Transfer != 16 || s.Matrix != 9 || s.FullRange)
            { why = "VUI del base layer diversa da quella prevista per la compatibilita' 6 (attesi range limitato, 9/16/9)"; return null; }
            basis.Add("OSSERVATO: VUI del base layer = range limitato, primarie 9, trasferimento 16, matrice 9, coerente con [P&L] Tabella 2 (ID 6: 0,9,16,9,2; chroma location non controllata)");
            long num, den;
            if (!FrameRate(tp.StnRate, out num, out den)) { why = "frequenza dei fotogrammi STN sconosciuta (codice " + tp.StnRate + ")"; return null; }
            int level = LevelFor(s.Width, s.Height, num, den);
            if (level < 0) { why = "nessun livello della tabella compatibile"; return null; }
            double fps = (double)num / den;
            basis.Add("CALCOLATO: livello " + level.ToString("00") + " = minimo livello di [P&L] Tabella 4 con larghezza >= " + s.Width + " e pixel rate >= "
                + ((double)s.Width * s.Height * fps).ToString("N0", CultureInfo.InvariantCulture) + " pixel/s (" + s.Width + "x" + s.Height + " @ " + fps.ToString("0.###", CultureInfo.InvariantCulture) + " fps, frequenza dal codice STN " + tp.StnRate + ")");
            basis.Add("INFERITO: profilo 7 = unico profilo a doppio strato in [P&L] Tabella 1 per HEVC 10 bit con EL a 1/4 per UHD (usato dai Blu-ray UHD); NON dichiarato dal disco");
            basis.Add("INFERITO: compatibilita' 6 (\"Ultra HD Blu-ray Disc HDR\") = valore di [P&L] Tabella 1 per il profilo 7; NON dichiarato dal disco");
            basis.Add("INFERITO: livello = minimo compatibile; il livello scelto in authoring non e' dichiarato dal disco e potrebbe essere superiore");
            basis.Add("DA SPECIFICA [ISO]: dv_version 1.0, dv_md_compression 0 (obbligatorio per profili <= 7), dv_feature_flags 0 (valore predefinito: 'non noto')");
            DoviConfig d = new DoviConfig
            {
                Found = true, Derived = true, VersionMajor = 1, VersionMinor = 0, Profile = 7, Level = level,
                Rpu = 1, El = 1, Bl = 1, Compat = 6, DependencyPid = tp.ElPid
            };
            d.Basis = basis;
            return d;
        }
    }
}

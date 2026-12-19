// Modello dati della versione autonoma: titoli BDMV, tracce pianificate, controlli, job.
using System;
using System.Collections.Generic;

namespace Brs
{
    // Configurazione Dolby Vision letta dal descrittore DOVI (tag 0xB0) del PMT.
    public class DoviConfig
    {
        public bool Found;
        public int VersionMajor = 1, VersionMinor, Profile = -1, Level = -1, Rpu, El, Bl, Compat, DependencyPid = -1;
        // Derived = configurazione RICAVATA dal flusso e dalle specifiche (non letta dal disco): mai certificabile.
        public bool Derived;
        public List<string> Basis = new List<string>();
        public string Describe()
        {
            if (!Found) return "assente";
            return string.Format("profilo {0}, livello {1}, RPU {2}, EL {3}, BL {4}, compatibilita' {5}", Profile, Level, Rpu, El, Bl, Compat) + (Derived ? " (RICAVATA, non letta dal disco)" : "");
        }
        public DoviConfig Clone() { DoviConfig c = (DoviConfig)MemberwiseClone(); c.Basis = new List<string>(Basis); return c; }
    }

    public class ClipRef
    {
        public string Name = "", Path, TsStatus = "n/d", ClpiError = "";
        public long Size, In, Out;
        public bool FullCoverage, MultiAngle;
    }

    // Una traccia di uscita pianificata (dalla playlist + PMT della prima clip).
    public class TrackPlan
    {
        public int Pid = -1, ElPid = -1, Coding, StreamType = -1;
        public int ElStnDynamicRange = -1, ElStnFormat = -1;   // voce DV della STN (tipo 4), se presente
        public string Kind = "", CodingName = "", Lang = "und", Role = "main", CodecId = "", Name = "";
        public bool Supported = true;
        public string Reason = "";
        public DoviConfig Dovi = new DoviConfig();
        public int Width, Height, Channels, SampleRate, BitDepth, StnFormat = -1, StnRate = -1, DynamicRange = -1;
        public bool HasRpu, HasHdr10Plus, HasMastering, HasCll, Forced, Default;
        public List<string> Notes = new List<string>();
        public string Key { get { return Kind + ":" + Pid.ToString("x4") + (Role == "main" ? "" : ":" + Role); } }
        public TrackPlan Clone() { TrackPlan c = (TrackPlan)MemberwiseClone(); c.Dovi = Dovi.Clone(); c.Notes = new List<string>(Notes); return c; }
        public string Describe()
        {
            string s = Kind + " PID 0x" + Pid.ToString("x4") + " " + CodingName;
            if (Kind != "video") s += " [" + Lang + "]";
            if (Role == "core") s += " (core AC-3 incorporato)";
            if (ElPid >= 0) s += " + EL PID 0x" + ElPid.ToString("x4");
            return s;
        }
    }

    public class TitleFlags
    {
        public bool ProbableExtra, Ambiguous, Duplicate, MultiAngle, Encrypted, MissingClips, PartialClips, Unreadable;
        public List<string> AmbiguousWith = new List<string>();
        public string DuplicateOf = "";
    }

    public class Title
    {
        public string Id = Guid.NewGuid().ToString("N");
        public string Kind = "Disc", SourcePath = "", Name = "", DisplayName = "", MplsPath = "", StnSummary = "";
        public double Duration = -1;
        public List<double> Chapters = new List<double>();
        public List<ClipRef> Clips = new List<ClipRef>();
        public List<TrackPlan> Tracks = new List<TrackPlan>();
        public long EstimatedBytes;
        public bool Scanned;
        public TitleFlags Flags = new TitleFlags();
        public List<string> Notes = new List<string>();
        public List<string> Problems = new List<string>();
        // Motivi per cui il motore integrato rifiuta il titolo (fail-closed, prima del remux).
        public List<string> Blockers = new List<string>();
        // Copia di compatibilita': flussi esclusi di proposito ("pid:ruolo"), i cui PES non contano come dati persi.
        public HashSet<string> Excluded = new HashSet<string>();
        // Traccia italiana AC-3 di compatibilita': chiave (TrackPlan.Key) della sorgente DTS; vuoto = opzione disattivata.
        public string Ac3SourceKey = "";
    }

    public class SourceInfo
    {
        public string Kind = "Disc", Path = "";
        public List<string> Notes = new List<string>();
        public List<string> Problems = new List<string>();
        public List<Title> Titles = new List<Title>();
    }

    public class AnalysisResult
    {
        public string Path = "";
        public List<SourceInfo> Sources = new List<SourceInfo>();
        public List<string> Warnings = new List<string>();
    }

    public enum CheckStatus { OK, NonConforme, NonVerificabile }

    public class Check
    {
        public string Area = "", Item = "", Expected = "", Actual = "", Note = "";
        public CheckStatus Status;
        public Check() { }
        public Check(string area, string item, string expected, string actual, CheckStatus st, string note = "")
        { Area = area; Item = item; Expected = expected ?? ""; Actual = actual ?? ""; Status = st; Note = note ?? ""; }
    }

    public class JobRequest
    {
        public string Id = Guid.NewGuid().ToString("N");
        public Title Title;
        public string Destination = "", OutputName = "";
        // Modalita': "archivio" (default) o "jellyfin" (copia di compatibilita' separata, solo su richiesta).
        public string Mode = "archivio";
        // Archivio con Dolby Vision ricavato: solo con scelta esplicita si conserva una copia separata NON VERIFICATA.
        public bool AllowUnverifiedCopy;
        // Opzione esplicita (default: no): aggiunge la traccia italiana Dolby Digital 5.1 di compatibilita'.
        public bool AddAc3Ita;
        // Jellyfin: chiavi (TrackPlan.Key) delle tracce audio/sottotitoli da copiare e traccia audio predefinita.
        public List<string> CompatKeys;
        public string CompatDefaultAudio = "";
        public string Status = "In coda";
        public JobResult Result;
    }

    public class JobResult
    {
        public string JobId = "", Title = "", Source = "", Playlist = "", Destination = "";
        public string Engine = "Motore integrato BDMV -> MKV (autonomo)";
        public string Mode = "Archivio (remux senza ricodifica)";
        public string UnverifiedPath = "", PlanText = "";
        public string Status = "", FinalPath = "", TempDir = "", KeptTemp = "", StartedAt = "", EndedAt = "", ReportTxt = "", ReportJson = "", OutputSha256 = "";
        public bool Published;
        public long OutputBytes;
        public List<string> Reasons = new List<string>();
        public List<string> Warnings = new List<string>();
        public List<Check> Checks = new List<Check>();
        public List<string> TrackSummary = new List<string>();
    }
}

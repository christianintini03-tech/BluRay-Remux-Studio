// BluRay Remux Studio (autonomo) - utilita' comuni: JSON, impostazioni, percorsi, stato dei job.
// Nessun avvio di processi esterni, nessun accesso di rete, nessuna ricerca nel PATH.
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

namespace Brs
{
    public static class Hex
    {
        public static string Of(byte[] h) { StringBuilder sb = new StringBuilder(); foreach (byte b in h) sb.Append(b.ToString("x2")); return sb.ToString(); }
    }

    // Hash SHA-256 di una sequenza di unita' (ogni unita' preceduta dalla sua lunghezza a 32 bit).
    public class UnitHash
    {
        SHA256 _s = new SHA256CryptoServiceProvider();
        public long Units, Bytes;
        public string Value = "";
        bool _done;
        readonly bool _framed;
        // framed = false: hash del flusso concatenato (i confini delle unita' non contano).
        public UnitHash(bool framed = true) { _framed = framed; }
        public void Add(byte[] d, int off, int len)
        {
            byte[] l = new byte[] { (byte)(len >> 24), (byte)(len >> 16), (byte)(len >> 8), (byte)len };
            if (_framed) _s.TransformBlock(l, 0, 4, null, 0);
            if (len > 0) _s.TransformBlock(d, off, len, null, 0);
            Units++; Bytes += len;
        }
        public void AddLong(long v)
        {
            byte[] b = BitConverter.GetBytes(v);
            _s.TransformBlock(b, 0, 8, null, 0);
            Units++;
        }
        public string Finish()
        {
            if (!_done) { _s.TransformFinalBlock(new byte[0], 0, 0); Value = Hex.Of(_s.Hash); _done = true; }
            return Value;
        }
    }

    public class CancelFlag
    {
        private volatile bool _c;
        public bool IsCancelled { get { return _c; } }
        public void Cancel() { _c = true; }
    }

    public class OperationCancelled : Exception { public OperationCancelled() : base("Operazione annullata") { } }

    // Stato condiviso tra thread di lavoro e UI (thread-safe).
    public class JobState
    {
        private readonly object _lock = new object();
        private double _progress = -1;
        private string _phase = "";
        public readonly ConcurrentQueue<string> Log = new ConcurrentQueue<string>();
        public double Progress { get { lock (_lock) return _progress; } set { lock (_lock) _progress = value; } }
        public string Phase { get { lock (_lock) return _phase; } set { lock (_lock) _phase = value ?? ""; } }
        public void AddLog(string line)
        {
            Log.Enqueue(DateTime.Now.ToString("HH:mm:ss") + "  " + line);
            while (Log.Count > 20000) { string d; Log.TryDequeue(out d); }
        }
        public string[] DrainLog(int max)
        {
            List<string> r = new List<string>();
            string s;
            while (r.Count < max && Log.TryDequeue(out s)) r.Add(s);
            return r.ToArray();
        }
    }

    public static class Tools
    {
        public static void Log(JobState s, string m) { if (s != null) s.AddLog(m); }
        public static void Phase(JobState s, string phase, double progress = -1)
        {
            if (s == null) return;
            s.Phase = phase; s.Progress = progress; s.AddLog("== " + phase);
        }
    }

    public static class Json
    {
        static JavaScriptSerializer Ser()
        {
            JavaScriptSerializer s = new JavaScriptSerializer();
            s.MaxJsonLength = int.MaxValue;
            s.RecursionLimit = 1000;
            return s;
        }

        public static object Parse(string text) { return Ser().DeserializeObject(text); }

        public static object Get(object o, string key)
        {
            IDictionary<string, object> d = o as IDictionary<string, object>;
            object v;
            if (d != null && d.TryGetValue(key, out v)) return v;
            return null;
        }

        public static string Str(object o, string key, string def = "")
        {
            object v = Get(o, key);
            return v == null ? def : Convert.ToString(v, CultureInfo.InvariantCulture);
        }

        public static double Dbl(object o, string key, double def)
        {
            object v = Get(o, key);
            if (v == null) return def;
            double r;
            if (double.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out r)) return r;
            return def;
        }

        public static object[] Arr(object o, string key)
        {
            object v = Get(o, key);
            object[] a = v as object[];
            if (a != null) return a;
            ArrayList al = v as ArrayList;
            if (al != null) return al.ToArray();
            return new object[0];
        }

        public static string Write(object o)
        {
            StringBuilder sb = new StringBuilder();
            WriteVal(sb, o, 0);
            return sb.ToString();
        }

        static void Indent(StringBuilder sb, int n) { sb.Append('\n'); sb.Append(' ', n * 2); }

        static void WriteVal(StringBuilder sb, object o, int lvl)
        {
            if (o == null) { sb.Append("null"); return; }
            if (o is string) { WriteStr(sb, (string)o); return; }
            if (o is bool) { sb.Append((bool)o ? "true" : "false"); return; }
            if (o is double || o is float || o is decimal) { sb.Append(Convert.ToDouble(o).ToString("R", CultureInfo.InvariantCulture)); return; }
            if (o is int || o is long || o is short || o is byte || o is uint || o is ulong) { sb.Append(Convert.ToString(o, CultureInfo.InvariantCulture)); return; }
            IDictionary d = o as IDictionary;
            if (d != null)
            {
                sb.Append('{');
                bool first = true;
                foreach (DictionaryEntry e in d)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    Indent(sb, lvl + 1);
                    WriteStr(sb, Convert.ToString(e.Key)); sb.Append(": ");
                    WriteVal(sb, e.Value, lvl + 1);
                }
                if (!first) Indent(sb, lvl);
                sb.Append('}');
                return;
            }
            IEnumerable en = o as IEnumerable;
            if (en != null)
            {
                sb.Append('[');
                bool first = true;
                foreach (object x in en)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    Indent(sb, lvl + 1);
                    WriteVal(sb, x, lvl + 1);
                }
                if (!first) Indent(sb, lvl);
                sb.Append(']');
                return;
            }
            WriteStr(sb, o.ToString());
        }

        static void WriteStr(StringBuilder sb, string s)
        {
            sb.Append('"');
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }
    }

    // Impostazioni minime: nessun percorso di strumenti esterni (il motore e' integrato).
    public class Settings
    {
        public string Destination = "";
        public string ReportsDir = "";
        public bool KeepRejectedTemp;
        public double ChapterToleranceSec = 0.002;
        public double ExtraMaxMinutes = 20;
        public double AmbiguityPercent = 2.0;
        public long SpaceMarginBytes = 268435456;
        // Cartella ESPLICITA di DLL FFmpeg sostituite dall'utente (vuota = DLL ufficiali del pacchetto). Mai cercata nel PATH.
        public string FfmpegUserDir = "";

        public static string AppDir { get { return AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\'); } }
        static string dataDir;
        // Cartella dati (config, report, log): accanto all'exe se scrivibile (uso portatile), altrimenti
        // %LOCALAPPDATA%\BluRayRemuxStudio (exe in una cartella protetta, es. Program Files, con utente standard).
        public static string DataDir
        {
            get
            {
                if (dataDir != null) return dataDir;
                string d = ChooseDataDir(AppDir, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BluRayRemuxStudio"));
                dataDir = d;
                return d;
            }
        }
        public static string ChooseDataDir(string exeDir, string userDataDir) { return PathUtil.CanWrite(exeDir) ? exeDir : userDataDir; }
        public static string DefaultPath { get { return Path.Combine(DataDir, "config\\settings.json"); } }

        public static Settings Load(string path)
        {
            Settings s = new Settings();
            if (!File.Exists(path)) return s;
            object j = Json.Parse(File.ReadAllText(path, Encoding.UTF8));
            s.Destination = Json.Str(j, "Destination", "");
            s.ReportsDir = Json.Str(j, "ReportsDir", "");
            s.KeepRejectedTemp = Json.Str(j, "KeepRejectedTemp", "False").Equals("True", StringComparison.OrdinalIgnoreCase);
            s.ExtraMaxMinutes = Json.Dbl(j, "ExtraMaxMinutes", s.ExtraMaxMinutes);
            s.AmbiguityPercent = Json.Dbl(j, "AmbiguityPercent", s.AmbiguityPercent);
            s.SpaceMarginBytes = (long)Json.Dbl(j, "SpaceMarginBytes", s.SpaceMarginBytes);
            s.FfmpegUserDir = Json.Str(j, "FfmpegUserDir", "");
            return s;
        }

        public void Save(string path)
        {
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["Destination"] = Destination; d["ReportsDir"] = ReportsDir; d["KeepRejectedTemp"] = KeepRejectedTemp;
            d["ExtraMaxMinutes"] = ExtraMaxMinutes; d["AmbiguityPercent"] = AmbiguityPercent; d["SpaceMarginBytes"] = SpaceMarginBytes;
            if (!string.IsNullOrEmpty(FfmpegUserDir)) d["FfmpegUserDir"] = FfmpegUserDir;
            string dir = Path.GetDirectoryName(path);
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(tmp, Json.Write(d), new UTF8Encoding(true));
            if (File.Exists(path)) File.Replace(tmp, path, null); else File.Move(tmp, path);
        }

        public string GetReportsDir()
        {
            string d = string.IsNullOrEmpty(ReportsDir) ? Path.Combine(DataDir, "reports") : ReportsDir;
            if (!Directory.Exists(d)) Directory.CreateDirectory(d);
            return d;
        }
    }

    public static class PathUtil
    {
        public static bool IsReparse(string path) { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }

        public static string Full(string p) { return Path.GetFullPath(p); }

        // Prova di scrittura: crea e rimuove una cartella vuota con nome univoco (mai file esistenti).
        public static bool CanWrite(string dir)
        {
            try
            {
                if (!Directory.Exists(dir)) return false;
                string p = Path.Combine(dir, ".brs-probe-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(p);
                Directory.Delete(p, false);
                return true;
            }
            catch (UnauthorizedAccessException) { return false; }
            catch (IOException) { return false; }
            catch (System.Security.SecurityException) { return false; }
        }

        // Messaggio comprensibile per gli errori di I/O piu' comuni (disco pieno, permessi).
        public static string DescribeIo(Exception ex)
        {
            int code = ex.HResult & 0xFFFF;
            if (ex is IOException && (code == 112 || code == 39))
                return "Spazio su disco esaurito durante la scrittura (" + ex.Message.Trim() + "): nessun file pubblicato, file esistenti intatti.";
            if (ex is IOException && code == 223)
                return "File troppo grande per il file system della destinazione (es. FAT32, massimo 4 GB): " + ex.Message.Trim() + "; nessun file pubblicato.";
            if (ex is UnauthorizedAccessException || code == 5)
                return "Accesso negato (" + ex.Message.Trim() + "): controllare i permessi della cartella; nessun file pubblicato.";
            return ex.Message;
        }

        public static bool IsInside(string child, string parent)
        {
            string c = Full(child).TrimEnd('\\') + "\\";
            string p = Full(parent).TrimEnd('\\') + "\\";
            return c.StartsWith(p, StringComparison.OrdinalIgnoreCase);
        }

        public class Children
        {
            public List<DirectoryInfo> Dirs = new List<DirectoryInfo>();
            public List<FileInfo> Files = new List<FileInfo>();
            public List<string> Skipped = new List<string>();
        }

        // Enumerazione che non segue junction/symlink/reparse point.
        public static Children SafeChildren(string dir)
        {
            Children r = new Children();
            foreach (FileSystemInfo e in new DirectoryInfo(dir).EnumerateFileSystemInfos())
            {
                if ((e.Attributes & FileAttributes.ReparsePoint) != 0) { r.Skipped.Add(e.FullName); continue; }
                if (e is DirectoryInfo) r.Dirs.Add((DirectoryInfo)e); else r.Files.Add((FileInfo)e);
            }
            r.Dirs.Sort(delegate (DirectoryInfo a, DirectoryInfo b) { return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase); });
            r.Files.Sort(delegate (FileInfo a, FileInfo b) { return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase); });
            return r;
        }

        public static string SafeFileName(string name)
        {
            StringBuilder sb = new StringBuilder();
            char[] invalid = Path.GetInvalidFileNameChars();
            foreach (char c in name ?? "") sb.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
            string n = sb.ToString().Trim().TrimEnd('.', ' ');
            if (n.Length == 0) n = "titolo";
            if (Regex.IsMatch(n, "^(?i)(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\\..*)?$")) n = "_" + n;
            if (n.Length > 180) n = n.Substring(0, 180);
            return n;
        }

        public static string Duration(double s)
        {
            if (s < 0 || double.IsNaN(s)) return "?";
            TimeSpan t = TimeSpan.FromSeconds(Math.Round(s));
            return string.Format("{0}:{1:00}:{2:00}", (int)Math.Floor(t.TotalHours), t.Minutes, t.Seconds);
        }

        public static string Bytes(double b)
        {
            if (b >= 1073741824) return (b / 1073741824).ToString("N2") + " GB";
            if (b >= 1048576) return (b / 1048576).ToString("N1") + " MB";
            return b.ToString("N0") + " B";
        }

        public static string Inv(double d) { return d.ToString("0.###", CultureInfo.InvariantCulture); }

        // Apertura sempre in sola lettura, condivisa in lettura: la sorgente non viene mai modificata.
        public static FileStream OpenSource(string path, int buffer = 1 << 20)
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, buffer, FileOptions.SequentialScan);
        }
    }

    public static class Disk
    {
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool GetDiskFreeSpaceEx(string dir, out ulong freeAvail, out ulong total, out ulong totalFree);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        static extern uint GetDriveType(string root);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool GetVolumePathName(string file, StringBuilder volume, int len);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool GetVolumeInformation(string root, StringBuilder name, int nameLen, out uint serial, out uint maxComp, out uint flags, StringBuilder fs, int fsLen);

        public static Func<string, string> TestFileSystemOverride;
        // Nome del file system del volume che contiene dir (es. NTFS, exFAT, FAT32); "" se non determinabile.
        public static string FileSystemName(string dir)
        {
            if (TestFileSystemOverride != null) return TestFileSystemOverride(dir);
            StringBuilder vol = new StringBuilder(1024), name = new StringBuilder(261), fs = new StringBuilder(261);
            if (!GetVolumePathName(Path.GetFullPath(dir), vol, vol.Capacity)) return "";
            uint serial, maxComp, flags;
            if (!GetVolumeInformation(vol.ToString(), name, name.Capacity, out serial, out maxComp, out flags, fs, fs.Capacity)) return "";
            return fs.ToString();
        }

        // Funziona anche con percorsi UNC (DriveInfo no).
        public static long FreeBytes(string dir)
        {
            ulong a, t, f;
            string d = dir;
            if (!d.EndsWith("\\")) d += "\\";
            if (!GetDiskFreeSpaceEx(d, out a, out t, out f)) return -1;
            return (long)a;
        }

        // 2 = rimovibile, 3 = fisso, 4 = rete, 5 = ottico, 6 = RAM disk.
        public static string DriveKind(string path)
        {
            string full = PathUtil.Full(path);
            if (full.StartsWith("\\\\")) return "rete (UNC)";
            string root = Path.GetPathRoot(full);
            switch (GetDriveType(root))
            {
                case 2: return "rimovibile"; case 3: return "fisso"; case 4: return "rete"; case 5: return "ottico"; case 6: return "RAM disk";
                default: return "sconosciuto";
            }
        }

        // Controllo leggibilita' BDAV/M2TS: 192 byte per pacchetto, sync 0x47 all'offset 4,
        // copy_permission_indicator a zero. Unita' allineate da 6144 byte (32 pacchetti) come AACS.
        // Ritorna "chiaro", "cifrato" oppure "non-m2ts".
        public static string CheckM2ts(string path)
        {
            using (FileStream fs = PathUtil.OpenSource(path, 65536))
            {
                long len = fs.Length;
                if (len < 192) return "non-m2ts";
                long units = len / 6144;
                List<long> offs = new List<long>();
                offs.Add(0);
                if (units > 2) { offs.Add((units / 2) * 6144); offs.Add((units - 1) * 6144); }
                byte[] u = new byte[6144];
                bool anyEncrypted = false;
                foreach (long off in offs)
                {
                    fs.Seek(off, SeekOrigin.Begin);
                    int n = 0;
                    while (n < 6144) { int k = fs.Read(u, n, 6144 - n); if (k <= 0) break; n += k; }
                    int packets = n / 192;
                    if (packets == 0) continue;
                    if (u[4] != 0x47) return off == 0 ? "non-m2ts" : "cifrato";
                    for (int i = 0; i < packets; i++)
                    {
                        if (u[i * 192 + 4] != 0x47) { anyEncrypted = true; break; }
                        if ((u[i * 192] & 0xC0) != 0) { anyEncrypted = true; break; }
                    }
                }
                return anyEncrypted ? "cifrato" : "chiaro";
            }
        }
    }
}

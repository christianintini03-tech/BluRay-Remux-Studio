// Confronto in sola lettura con il report di un remux gia' completato.
// Non si accede mai a un percorso contenuto nel report: entrambi i file sono scelti dall'utente.
using System;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace Brs
{
    internal enum CopyStatus { Identical, DifferentSize, DifferentContent, Cancelled, Unavailable }

    internal sealed class CopyResult
    {
        public readonly CopyStatus Status;
        public readonly string Message, Details;
        public CopyResult(CopyStatus status, string message, string details = "")
        { Status = status; Message = message; Details = details; }
        public int ExitCode
        {
            get { return Status == CopyStatus.Identical ? 0 :
                Status == CopyStatus.DifferentSize || Status == CopyStatus.DifferentContent ? 1 :
                Status == CopyStatus.Cancelled ? 3 : 2; }
        }
    }

    internal static class CopyCheck
    {
        private sealed class Reference
        {
            public long Size;
            public string Hash;
            public bool Unverified;
        }
        const int Chunk = 1024 * 1024, MaxReport = 4 * 1024 * 1024;
        const string InvalidReport = "Seleziona il report JSON o TXT generato per il file MKV.";
        const string NotSaved = "Il report non documenta un MKV salvato; non può essere usato per il confronto.";
        const string NoFingerprint = "Il report non contiene una dimensione e un'impronta SHA-256 complete.";
        const string Separate = "Nessun file pubblicato come conforme. Copia separata NON VERIFICATA (scelta esplicita): ";

        static Reference Load(string path)
        {
            string ext = Path.GetExtension(path);
            bool json = string.Equals(ext, ".json", StringComparison.OrdinalIgnoreCase);
            if (!json && !string.Equals(ext, ".txt", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException(InvalidReport);
            string body;
            using (FileStream f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                long bytes = f.Length;
                if (bytes <= 0 || bytes > MaxReport) throw new InvalidDataException("Report vuoto o oltre il limite di 4 MiB.");
                byte[] contents = new byte[(int)bytes];
                int at = 0;
                while (at < contents.Length)
                {
                    int n = f.Read(contents, at, contents.Length - at);
                    if (n == 0) throw new InvalidDataException("Report incompleto durante la lettura.");
                    at += n;
                }
                if (f.ReadByte() != -1) throw new InvalidDataException("Report cambiato durante la lettura.");
                using (StreamReader reader = new StreamReader(new MemoryStream(contents, false), Encoding.UTF8, true)) body = reader.ReadToEnd();
            }
            string hash, length;
            bool published, separate;
            if (json)
            {
                object j;
                try { j = new JavaScriptSerializer { MaxJsonLength = MaxReport, RecursionLimit = 48 }.DeserializeObject(body); }
                catch (ArgumentException) { throw new InvalidDataException(InvalidReport); }
                catch (InvalidOperationException) { throw new InvalidDataException(InvalidReport); }
                if (Json.Str(j, "Applicazione") != "BluRay Remux Studio (autonomo, motore integrato)") throw new InvalidDataException(InvalidReport);
                object flag = Json.Get(j, "Published");
                published = object.Equals(flag, true) && Json.Str(j, "Status") == "Verificato" && !string.IsNullOrWhiteSpace(Json.Get(j, "FinalPath") as string);
                separate = object.Equals(flag, false) && Json.Str(j, "Status") == "Non verificabile" && !string.IsNullOrWhiteSpace(Json.Get(j, "UnverifiedCopy") as string);
                hash = Json.Get(j, "OutputSha256") as string;
                length = Json.Str(j, "OutputBytes");
            }
            else
            {
                using (StringReader r = new StringReader(body))
                {
                    if (r.ReadLine() != "BluRay Remux Studio (autonomo) - Report di verifica") throw new InvalidDataException(InvalidReport);
                    string line;
                    do { line = r.ReadLine(); } while (line != null && line.Length > 0);
                    string status = r.ReadLine(), file = r.ReadLine() ?? "";
                    published = status == "ESITO: Verificato" && file.StartsWith("File pubblicato: ", StringComparison.Ordinal) && file.Length > "File pubblicato: ".Length;
                    separate = status == "ESITO: Non verificabile" && file.StartsWith(Separate, StringComparison.Ordinal) && file.Length > Separate.Length;
                    Match m = Regex.Match(r.ReadLine() ?? "", @"\ASHA-256 del file MKV: ([0-9a-fA-F]{64}) \(([0-9]+) byte\)\z", RegexOptions.CultureInvariant);
                    hash = m.Groups[1].Value; length = m.Groups[2].Value;
                }
            }
            if (!published && !separate) throw new InvalidDataException(NotSaved);
            long size;
            if (hash == null || !Regex.IsMatch(hash, @"\A[0-9a-fA-F]{64}\z") ||
                !long.TryParse(length, NumberStyles.None, CultureInfo.InvariantCulture, out size) || size <= 0)
                throw new InvalidDataException(NoFingerprint);
            return new Reference { Size = size, Hash = hash, Unverified = separate };
        }

        static void CheckCancel(CancelFlag c) { if (c != null && c.IsCancelled) throw new OperationCancelled(); }

        public static CopyResult Run(string report, string mkv, CancelFlag cancel, JobState state)
        {
            Tools.Phase(state, "Verifica copia MKV: confronto con il report", 0);
            Action<long, long> progress = null;
            if (state != null) progress = (n, size) => state.Progress = Math.Min(99.9, 100.0 * n / size);
            CopyResult r = Compare(report, mkv, cancel, progress);
            if (state != null && (r.Status == CopyStatus.Identical || r.Status == CopyStatus.DifferentContent)) state.Progress = 100;
            return r;
        }

        internal static CopyResult Compare(string report, string mkv, CancelFlag cancel, Action<long, long> onProgress)
        {
            try
            {
                CheckCancel(cancel);
                Reference reference = Load(report);
                CheckCancel(cancel);
                using (FileStream f = new FileStream(mkv, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan))
                {
                    long actualSize = f.Length;
                    CheckCancel(cancel);
                    if (actualSize != reference.Size)
                        return new CopyResult(CopyStatus.DifferentSize, "Dimensione diversa dal report: controlla di aver scelto il film e il report giusti e che la copia sia terminata.",
                            "Byte nel report: " + reference.Size + "; nel file selezionato: " + actualSize + ". Il contenuto non è stato confrontato.");
                    byte[] b = new byte[Chunk];
                    long read = 0;
                    using (SHA256 sha = new SHA256CryptoServiceProvider())
                    {
                        for (;;)
                        {
                            CheckCancel(cancel);
                            int n = f.Read(b, 0, b.Length);
                            if (n == 0) break;
                            sha.TransformBlock(b, 0, n, null, 0);
                            read += n;
                            if (onProgress != null) onProgress(read, reference.Size);
                        }
                        CheckCancel(cancel);
                        if (read != reference.Size || f.Length != actualSize)
                            return new CopyResult(CopyStatus.Unavailable, "Lettura incompleta o file cambiato durante il controllo. Riprova a trasferimento terminato.");
                        sha.TransformFinalBlock(new byte[0], 0, 0);
                        string digest = Hex.Of(sha.Hash);
                        CheckCancel(cancel);
                        string detail = "SHA-256 del report: " + reference.Hash + Environment.NewLine + "SHA-256 della copia: " + digest;
                        if (!string.Equals(digest, reference.Hash, StringComparison.OrdinalIgnoreCase))
                            return new CopyResult(CopyStatus.DifferentContent, "Stessa dimensione, contenuto diverso dal report. Controlla prima di ricopiare il file; non è una diagnosi del disco.", detail);
                        string message = "Copia identica al file descritto nel report (dimensione e SHA-256).";
                        if (reference.Unverified) message += " Il remux originale resta NON VERIFICATO.";
                        return new CopyResult(CopyStatus.Identical, message + " Non è un test di riproduzione su TV.", detail);
                    }
                }
            }
            catch (OperationCancelled) { return new CopyResult(CopyStatus.Cancelled, "Verifica annullata: nessun esito sul file."); }
            catch (Exception ex)
            {
                if (!(ex is IOException || ex is InvalidDataException || ex is UnauthorizedAccessException || ex is ArgumentException ||
                      ex is NotSupportedException || ex is System.Security.SecurityException || ex is CryptographicException))
                    throw;
                return new CopyResult(CopyStatus.Unavailable, "Verifica non completata: " + ex.Message);
            }
        }
    }
}
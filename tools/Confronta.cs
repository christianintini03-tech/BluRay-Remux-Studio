// Collaudo: confronta due MKV (es. estratto senza e con la traccia AC-3 di compatibilita'). Per ogni traccia presente
// in entrambi: intestazione TrackEntry byte per byte (escluso TrackUID, casuale per costruzione) e sequenza completa di
// blocchi (tempo, flag keyframe, dati) con SHA-256. Riporta le tracce presenti in uno solo dei due file e i capitoli.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Brs
{
    static class Confronta
    {
        class Seq { public SHA256 H = SHA256.Create(); public long Blocks, Bytes, FirstMs = long.MinValue, LastMs; public string Hex = ""; }

        static Dictionary<int, Seq> Read(string path, out MkvFile f)
        {
            Dictionary<int, Seq> d = new Dictionary<int, Seq>();
            MkvReader rd = new MkvReader(path, null);
            rd.OnBlock = (tr, ms, key, data, off, len) =>
            {
                Seq s; if (!d.TryGetValue(tr, out s)) { s = new Seq(); d[tr] = s; }
                byte[] meta = BitConverter.GetBytes(ms).Concat(new byte[] { (byte)(key ? 1 : 0) }).Concat(BitConverter.GetBytes(len)).ToArray();
                s.H.TransformBlock(meta, 0, meta.Length, null, 0); s.H.TransformBlock(data, off, len, null, 0);
                s.Blocks++; s.Bytes += len; if (s.FirstMs == long.MinValue) s.FirstMs = ms; s.LastMs = ms;
            };
            f = rd.Read();
            foreach (Seq s in d.Values) { s.H.TransformFinalBlock(new byte[0], 0, 0); s.Hex = Hex.Of(s.H.Hash); }
            return d;
        }

        // TrackEntry senza l'elemento TrackUID (0x73C5)
        static byte[] NoUid(byte[] body)
        {
            MemoryStream m = new MemoryStream();
            int p = 0;
            while (p < body.Length)
            {
                int st = p, b = body[p];
                int il = b >= 0x80 ? 1 : b >= 0x40 ? 2 : b >= 0x20 ? 3 : b >= 0x10 ? 4 : 0;
                if (il == 0) throw new InvalidDataException("ID EBML non valido");
                uint id = 0; for (int i = 0; i < il; i++) id = (id << 8) | body[p + i];
                p += il;
                int s0 = body[p], sl = 1, mask = 0x80;
                while (sl <= 8 && (s0 & mask) == 0) { sl++; mask >>= 1; }
                long v = s0 & (mask - 1); for (int i = 1; i < sl; i++) v = (v << 8) | body[p + i];
                p += sl + (int)v;
                if (id != 0x73C5) m.Write(body, st, p - st);
            }
            return m.ToArray();
        }

        public static int Run(string[] args)
        {
            if (args.Length < 3) { Console.WriteLine("Uso: BrsDiagnosi.exe confronta <senza.mkv> <con.mkv> [rapporto.txt]"); return 2; }
            string a = Path.GetFullPath(args[1]), b = Path.GetFullPath(args[2]);
            List<string> rep = new List<string>();
            int diff = 0;
            Action<bool, string> chk = (ok, s) => { if (!ok) diff++; rep.Add((ok ? "[UGUALE]  " : "[DIVERSO] ") + s); };
            MkvFile fa, fb;
            Dictionary<int, Seq> da = Read(a, out fa), db = Read(b, out fb);
            rep.Add("CONFRONTO TRA DUE MKV (" + DateTime.Now.ToString("s") + ")");
            rep.Add("A (senza opzione): " + a + "  SHA-256 " + fa.Sha256);
            rep.Add("B (con opzione):   " + b + "  SHA-256 " + fb.Sha256);
            rep.Add("");
            for (int i = 0; i < fa.Tracks.Count; i++)
            {
                MkvTrackInfo t = fa.Tracks[i];
                MkvTrackInfo u = fb.Track(t.Number);
                string name = "Traccia " + t.Number + " " + t.CodecId + " [" + t.Lang + "]" + (t.Default ? " (predefinita)" : "");
                if (u == null) { chk(false, name + ": assente in B"); continue; }
                int j = fb.Tracks.IndexOf(u);
                chk(NoUid(fa.RawTrackEntries[i]).SequenceEqual(NoUid(fb.RawTrackEntries[j])), name + ": intestazione (TrackEntry, escluso TrackUID) " + (t.Default == u.Default ? "con stesso flag predefinito" : "FLAG PREDEFINITO CAMBIATO"));
                Seq x, y; da.TryGetValue(t.Number, out x); db.TryGetValue(t.Number, out y);
                if (x == null || y == null) { chk(x == null && y == null, name + ": blocchi (" + (x == null ? 0 : x.Blocks) + " in A, " + (y == null ? 0 : y.Blocks) + " in B)"); continue; }
                chk(x.Hex == y.Hex && x.Blocks == y.Blocks, name + ": " + x.Blocks + " blocchi / " + x.Bytes + " byte, SHA-256 di tempi+flag+dati A " + x.Hex.Substring(0, 16) + "... B " + y.Hex.Substring(0, 16) + "...");
            }
            foreach (MkvTrackInfo u in fb.Tracks.Where(z => fa.Track(z.Number) == null))
            {
                Seq y; db.TryGetValue(u.Number, out y);
                rep.Add("[SOLO B]  Traccia " + u.Number + " " + u.CodecId + " [" + u.Lang + "] \"" + u.Name + "\" default " + (u.Default ? 1 : 0) + ", " + u.Channels + " canali, " + (y == null ? 0 : y.Blocks) + " blocchi" + (y == null ? "" : " da " + y.FirstMs + " a " + y.LastMs + " ms"));
            }
            foreach (MkvTrackInfo u in fa.Tracks.Where(z => fb.Track(z.Number) == null)) chk(false, "Traccia " + u.Number + " presente solo in A");
            chk(fa.ChaptersMs.SequenceEqual(fb.ChaptersMs), "Capitoli: " + fa.ChaptersMs.Count + " in A, " + fb.ChaptersMs.Count + " in B");
            chk(Math.Abs(fa.DurationMs - fb.DurationMs) < 0.5, "Durata: " + fa.DurationMs + " ms in A, " + fb.DurationMs + " ms in B");
            rep.Add("");
            rep.Add(diff == 0 ? "ESITO: tutte le tracce di A sono identiche in B (B aggiunge solo le tracce indicate come SOLO B)" : "ESITO: " + diff + " differenze");
            foreach (string l in rep) Console.WriteLine(l);
            if (args.Length > 3) File.WriteAllLines(args[3], rep.ToArray(), new UTF8Encoding(true));
            return diff == 0 ? 0 : 1;
        }
    }
}

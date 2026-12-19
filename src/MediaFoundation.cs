// Accesso a Windows Media Foundation (API documentata di Windows, componenti di sistema in System32):
// Source Reader per leggere/decodificare, Sink Writer per codificare H.264 + AAC in MP4.
// Nessun componente scaricato o distribuito: le DLL sono quelle di Windows. Se mancano (edizioni N senza
// Media Feature Pack, codec non installati) la funzione viene segnalata come non disponibile.
// Questo e' l'UNICO file dell'app autorizzato a usare DllImport verso DLL di Media Foundation.
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace Brs
{
    [ComImport, Guid("2cd2d921-c447-44a7-a13c-4adabfc247e3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMFAttributes
    {
        [PreserveSig] int GetItem([In] ref Guid key, IntPtr pv);
        [PreserveSig] int GetItemType([In] ref Guid key, out int type);
        [PreserveSig] int CompareItem([In] ref Guid key, IntPtr pv, out bool result);
        [PreserveSig] int Compare(IMFAttributes theirs, int matchType, out bool result);
        [PreserveSig] int GetUINT32([In] ref Guid key, out int v);
        [PreserveSig] int GetUINT64([In] ref Guid key, out long v);
        [PreserveSig] int GetDouble([In] ref Guid key, out double v);
        [PreserveSig] int GetGUID([In] ref Guid key, out Guid v);
        [PreserveSig] int GetStringLength([In] ref Guid key, out int len);
        [PreserveSig] int GetString([In] ref Guid key, [Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder v, int size, out int len);
        [PreserveSig] int GetAllocatedString([In] ref Guid key, out IntPtr v, out int len);
        [PreserveSig] int GetBlobSize([In] ref Guid key, out int size);
        [PreserveSig] int GetBlob([In] ref Guid key, [Out] byte[] buf, int size, out int got);
        [PreserveSig] int GetAllocatedBlob([In] ref Guid key, out IntPtr buf, out int size);
        [PreserveSig] int GetUnknown([In] ref Guid key, [In] ref Guid riid, out IntPtr ppv);
        [PreserveSig] int SetItem([In] ref Guid key, IntPtr pv);
        [PreserveSig] int DeleteItem([In] ref Guid key);
        [PreserveSig] int DeleteAllItems();
        [PreserveSig] int SetUINT32([In] ref Guid key, int v);
        [PreserveSig] int SetUINT64([In] ref Guid key, long v);
        [PreserveSig] int SetDouble([In] ref Guid key, double v);
        [PreserveSig] int SetGUID([In] ref Guid key, [In] ref Guid v);
        [PreserveSig] int SetString([In] ref Guid key, [MarshalAs(UnmanagedType.LPWStr)] string v);
        [PreserveSig] int SetBlob([In] ref Guid key, [In] byte[] buf, int size);
        [PreserveSig] int SetUnknown([In] ref Guid key, [MarshalAs(UnmanagedType.IUnknown)] object v);
        [PreserveSig] int LockStore();
        [PreserveSig] int UnlockStore();
        [PreserveSig] int GetCount(out int n);
        [PreserveSig] int GetItemByIndex(int i, out Guid key, IntPtr pv);
        [PreserveSig] int CopyAllItems(IMFAttributes dest);
    }

    // IMFSample: i 30 slot iniziali sono quelli di IMFAttributes (si usano tramite cast a IMFAttributes).
    [ComImport, Guid("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMFSample
    {
        void a00(); void a01(); void a02(); void a03(); void a04(); void a05(); void a06(); void a07(); void a08(); void a09();
        void a10(); void a11(); void a12(); void a13(); void a14(); void a15(); void a16(); void a17(); void a18(); void a19();
        void a20(); void a21(); void a22(); void a23(); void a24(); void a25(); void a26(); void a27(); void a28(); void a29();
        [PreserveSig] int GetSampleFlags(out int flags);
        [PreserveSig] int SetSampleFlags(int flags);
        [PreserveSig] int GetSampleTime(out long t);
        [PreserveSig] int SetSampleTime(long t);
        [PreserveSig] int GetSampleDuration(out long d);
        [PreserveSig] int SetSampleDuration(long d);
        [PreserveSig] int GetBufferCount(out int n);
        [PreserveSig] int GetBufferByIndex(int i, out IMFMediaBuffer b);
        [PreserveSig] int ConvertToContiguousBuffer(out IMFMediaBuffer b);
        [PreserveSig] int AddBuffer(IMFMediaBuffer b);
        [PreserveSig] int RemoveBufferByIndex(int i);
        [PreserveSig] int RemoveAllBuffers();
        [PreserveSig] int GetTotalLength(out int len);
        [PreserveSig] int CopyToBuffer(IMFMediaBuffer b);
    }

    [ComImport, Guid("045FA593-8799-42b8-BC8D-8968C6453507"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMFMediaBuffer
    {
        [PreserveSig] int Lock(out IntPtr p, out int max, out int cur);
        [PreserveSig] int Unlock();
        [PreserveSig] int GetCurrentLength(out int len);
        [PreserveSig] int SetCurrentLength(int len);
        [PreserveSig] int GetMaxLength(out int len);
    }

    [ComImport, Guid("70ae66f2-c809-4e4f-8915-bdcb406b7993"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMFSourceReader
    {
        [PreserveSig] int GetStreamSelection(int stream, out bool selected);
        [PreserveSig] int SetStreamSelection(int stream, bool selected);
        [PreserveSig] int GetNativeMediaType(int stream, int index, [MarshalAs(UnmanagedType.IUnknown)] out object type);
        [PreserveSig] int GetCurrentMediaType(int stream, [MarshalAs(UnmanagedType.IUnknown)] out object type);
        [PreserveSig] int SetCurrentMediaType(int stream, IntPtr reserved, [MarshalAs(UnmanagedType.IUnknown)] object type);
        [PreserveSig] int SetCurrentPosition([In] ref Guid format, IntPtr propvar);
        [PreserveSig] int ReadSample(int stream, int control, out int actualStream, out int flags, out long timestamp, out IMFSample sample);
        [PreserveSig] int Flush(int stream);
        [PreserveSig] int GetServiceForStream(int stream, [In] ref Guid service, [In] ref Guid riid, out IntPtr ppv);
        [PreserveSig] int GetPresentationAttribute(int stream, [In] ref Guid key, IntPtr propvar);
    }

    [ComImport, Guid("3137f1cd-fe5e-4805-a5d8-fb477448cb3d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMFSinkWriter
    {
        [PreserveSig] int AddStream([MarshalAs(UnmanagedType.IUnknown)] object type, out int stream);
        [PreserveSig] int SetInputMediaType(int stream, [MarshalAs(UnmanagedType.IUnknown)] object type, IMFAttributes encodingParams);
        [PreserveSig] int BeginWriting();
        [PreserveSig] int WriteSample(int stream, IMFSample sample);
        [PreserveSig] int SendStreamTick(int stream, long timestamp);
        [PreserveSig] int PlaceMarker(int stream, IntPtr context);
        [PreserveSig] int NotifyEndOfSegment(int stream);
        [PreserveSig] int Flush(int stream);
        [PreserveSig] int DoFinalize();
        [PreserveSig] int GetServiceForStream(int stream, [In] ref Guid service, [In] ref Guid riid, out IntPtr ppv);
        [PreserveSig] int GetStatistics(int stream, IntPtr stats);
    }

    public class MfException : Exception
    {
        public readonly int HResult2;
        public MfException(string what, int hr) : base(what + " (HRESULT 0x" + hr.ToString("X8") + (Mf.Describe(hr).Length > 0 ? ", " + Mf.Describe(hr) : "") + ")") { HResult2 = hr; }
    }

    public static class Mf
    {
        const string MFPLAT = "mfplat.dll", MFRW = "mfreadwrite.dll";
        [DllImport(MFPLAT, ExactSpelling = true)] static extern int MFStartup(int version, int flags);
        [DllImport(MFPLAT, ExactSpelling = true)] static extern int MFShutdown();
        [DllImport(MFPLAT, ExactSpelling = true)] static extern int MFCreateMediaType([MarshalAs(UnmanagedType.IUnknown)] out object type);
        [DllImport(MFPLAT, ExactSpelling = true)] static extern int MFCreateAttributes(out IMFAttributes attrs, int initialSize);
        [DllImport(MFPLAT, ExactSpelling = true)] static extern int MFCreateSample(out IMFSample sample);
        [DllImport(MFPLAT, ExactSpelling = true)] static extern int MFCreateMemoryBuffer(int max, out IMFMediaBuffer buffer);
        [DllImport(MFRW, ExactSpelling = true, CharSet = CharSet.Unicode)] static extern int MFCreateSourceReaderFromURL(string url, IMFAttributes attrs, out IMFSourceReader reader);
        [DllImport(MFRW, ExactSpelling = true, CharSet = CharSet.Unicode)] static extern int MFCreateSinkWriterFromURL(string url, IntPtr byteStream, IMFAttributes attrs, out IMFSinkWriter writer);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr LoadLibraryEx(string name, IntPtr file, uint flags);
        [DllImport("kernel32.dll")] static extern bool FreeLibrary(IntPtr h);

        public const int MF_VERSION = 0x00020070;
        public const int FIRST_VIDEO = unchecked((int)0xFFFFFFFC), FIRST_AUDIO = unchecked((int)0xFFFFFFFD), ALL_STREAMS = unchecked((int)0xFFFFFFFE), MEDIASOURCE = unchecked((int)0xFFFFFFFF);
        public const int READERF_ERROR = 0x1, READERF_ENDOFSTREAM = 0x2, READERF_NEWSTREAM = 0x4, READERF_NATIVETYPECHANGED = 0x10, READERF_CURRENTTYPECHANGED = 0x20, READERF_STREAMTICK = 0x100;
        public const int MF_E_NO_MORE_TYPES = unchecked((int)0xC00D36B9), MF_E_INVALIDSTREAMNUMBER = unchecked((int)0xC00D36B3), MF_E_ATTRIBUTENOTFOUND = unchecked((int)0xC00D36E6);

        static Guid G(string s) { return new Guid(s); }
        static Guid FourCC(uint d1) { return new Guid(d1, 0x0000, 0x0010, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71); }
        static uint Cc(string s) { return (uint)(s[0] | (s[1] << 8) | (s[2] << 16) | (s[3] << 24)); }

        public static readonly Guid MT_MAJOR_TYPE = G("48eba18e-f8c9-4687-bf11-0a74c9f96a8f"), MT_SUBTYPE = G("f7e34c9a-42e8-4714-b74b-cb29d72c35e5"),
            MT_AVG_BITRATE = G("20332624-fb0d-4d9e-bd0d-cbf6786c102e"), MT_INTERLACE_MODE = G("e2724bb8-e676-4806-b4b2-a8d6efb44ccd"),
            MT_FRAME_SIZE = G("1652c33d-d6b2-4012-b834-72030849a37d"), MT_FRAME_RATE = G("c459a2e8-3d2c-4e44-b132-fee5156c7bb0"),
            MT_PIXEL_ASPECT_RATIO = G("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6"), MT_DEFAULT_STRIDE = G("644b4e48-1e02-4516-b0eb-c01ca9d49ac6"),
            MT_ALL_SAMPLES_INDEPENDENT = G("c9173739-5e56-461c-b713-46fb995cb95f"), MT_MPEG2_PROFILE = G("ad76a80b-2d5c-4e0b-b375-64e520137036"),
            MT_MPEG2_LEVEL = G("96f66574-11c5-4015-8666-bff516436da7"), MT_AUDIO_NUM_CHANNELS = G("37e48bf5-645e-4c5b-89de-ada9e29b696a"),
            MT_AUDIO_SAMPLES_PER_SECOND = G("5faeeae7-0290-4c31-9e8a-c534f68d9dba"), MT_AUDIO_BITS_PER_SAMPLE = G("f2deb57f-40fa-4764-aa33-ed4f2d1ff669"),
            MT_AUDIO_BLOCK_ALIGNMENT = G("322de230-9eeb-43bd-ab7a-ff412251541d"), MT_AUDIO_AVG_BYTES_PER_SECOND = G("1aab75c8-cfef-451c-ab95-ac034b8e1731"),
            MT_AUDIO_CHANNEL_MASK = G("55fb5765-644a-4caf-8479-938983bb1588"),
            MT_AAC_PAYLOAD_TYPE = G("bfbabe79-7434-4d1c-94f0-72a3b9e17188"), MT_AAC_PROFILE_LEVEL = G("7632f0e6-9538-4d61-acda-ea29c8c14456"),
            MT_VIDEO_ROTATION = G("c380465d-2271-428c-9b83-ecea3b4a85c1"), MT_TRANSFER_FUNCTION = G("5fb0fce9-be5c-4935-a811-ec838f8eed93"),
            MT_VIDEO_PRIMARIES = G("dbfbe4d7-0740-4ee0-8192-850ab0e21935"), MT_YUV_MATRIX = G("3e23d450-2c75-4d25-a00e-b91670d12327"),
            MT_VIDEO_NOMINAL_RANGE = G("c21b8ee5-b956-4071-8daf-325edf5cab11"), MT_MPEG_SEQUENCE_HEADER = G("3c036de7-3ad0-4c9e-9216-ee6d6ac21cb3"),
            PD_DURATION = G("6c990d33-bb8e-477a-8598-0d5d96fcd88a"), SD_LANGUAGE = G("00af2180-bdc2-423c-abca-f503593bc121"),
            SOURCE_READER_ENABLE_VIDEO_PROCESSING = G("fb394f3d-ccf1-42ee-bbb3-f9b845d5681d"),
            SOURCE_READER_ENABLE_ADVANCED_VIDEO_PROCESSING = G("0f81da2c-b537-4672-a8b2-a681b17307a3"),
            READWRITE_ENABLE_HARDWARE_TRANSFORMS = G("a634a91c-822b-41b9-a494-4de4643612b0"),
            SINK_WRITER_DISABLE_THROTTLING = G("08b845d8-2b74-4afe-9d53-be16d2d5ae4f"),
            TRANSCODE_CONTAINERTYPE = G("150ff23f-4abc-478b-ac4f-e1916fba1cca"),
            ContainerMPEG4 = G("dc6cd05d-b9d0-40ef-bd35-fa622c1ab28a"),
            MPEG4SINK_MOOV_BEFORE_MDAT = G("f672e3ac-e1e6-4f10-b5ec-5f3b30828816"),
            Video = G("73646976-0000-0010-8000-00AA00389B71"), Audio = G("73647561-0000-0010-8000-00AA00389B71");

        public static readonly Guid H264 = FourCC(Cc("H264")), HEVC = FourCC(Cc("HEVC")), NV12 = FourCC(Cc("NV12")), P010 = FourCC(Cc("P010")),
            YUY2 = FourCC(Cc("YUY2")), VP90 = FourCC(Cc("VP90")), AAC = FourCC(0x1610), PCM = FourCC(1), Float = FourCC(3), MP3 = FourCC(0x55),
            AC3 = G("e06d802c-db46-11cf-b4d1-00805f6cbbea"), EAC3 = G("a7fb87af-2d02-42fb-a4d4-05cd93843bdd");

        public static string SubtypeName(Guid g)
        {
            if (g == H264) return "H.264"; if (g == HEVC) return "HEVC"; if (g == NV12) return "NV12"; if (g == P010) return "P010 (10 bit)";
            if (g == VP90) return "VP9"; if (g == AAC) return "AAC"; if (g == PCM) return "PCM"; if (g == Float) return "PCM float"; if (g == MP3) return "MP3";
            if (g == AC3) return "AC-3"; if (g == EAC3) return "E-AC-3"; if (g == YUY2) return "YUY2";
            byte[] b = g.ToByteArray();
            if (b[4] == 0 && b[5] == 0 && b[6] == 0x10 && b[7] == 0)
            {
                uint d = BitConverter.ToUInt32(b, 0);
                if (d < 0x10000) return "formato 0x" + d.ToString("X4");
                StringBuilder sb = new StringBuilder();
                for (int i = 0; i < 4; i++) { char c = (char)b[i]; sb.Append(c >= 32 && c < 127 ? c : '?'); }
                return sb.ToString();
            }
            return g.ToString();
        }

        public static string Describe(int hr)
        {
            switch (hr)
            {
                case unchecked((int)0xC00D36C4): return "formato o codec non supportato da Media Foundation";
                case unchecked((int)0xC00D5212): return "nessun decodificatore/codificatore adatto installato";
                case unchecked((int)0xC00D36B4): return "tipo di dati non accettato";
                case unchecked((int)0xC00D36E6): return "attributo assente";
                case unchecked((int)0x80070002): return "file non trovato";
                case unchecked((int)0x80070005): return "accesso negato";
                case unchecked((int)0xC00D36B9): return "nessun altro tipo disponibile";
                case unchecked((int)0xC00D36B3): return "flusso inesistente";
                case unchecked((int)0xC00D4A44): return "media type non compatibile con il sink";
            }
            return "";
        }

        public static void Check(int hr, string what) { if (hr < 0) throw new MfException(what, hr); }

        // Verifica effettiva: le DLL di sistema esistono in System32 e MFStartup riesce. Nessuna ricerca nel PATH.
        static readonly object gate = new object();
        static int refs;
        static string availability;
        public static bool Available(out string why)
        {
            lock (gate)
            {
                if (availability == null)
                {
                    string sys = Environment.GetFolderPath(Environment.SpecialFolder.System);
                    List<string> missing = new List<string>();
                    foreach (string d in new[] { MFPLAT, MFRW, "mfh264enc.dll", "mfAACEnc.dll" })
                        if (!System.IO.File.Exists(System.IO.Path.Combine(sys, d))) missing.Add(d);
                    if (missing.Count > 0) availability = "componenti di Windows Media Foundation assenti in " + sys + ": " + string.Join(", ", missing.ToArray()) + " (edizione N di Windows senza Media Feature Pack?)";
                    else
                    {
                        // LOAD_LIBRARY_SEARCH_SYSTEM32 (0x800): solo dalla cartella di sistema
                        IntPtr h = LoadLibraryEx(MFPLAT, IntPtr.Zero, 0x800), h2 = LoadLibraryEx(MFRW, IntPtr.Zero, 0x800);
                        if (h == IntPtr.Zero || h2 == IntPtr.Zero) availability = "impossibile caricare mfplat.dll/mfreadwrite.dll dalla cartella di sistema";
                        else
                        {
                            try
                            {
                                int hr = MFStartup(MF_VERSION, 0);
                                if (hr < 0) availability = "MFStartup non riuscito (0x" + hr.ToString("X8") + ")";
                                else { MFShutdown(); availability = ""; }
                            }
                            catch (Exception ex) { availability = "Media Foundation non utilizzabile: " + ex.Message; }
                        }
                    }
                }
                why = availability;
                return availability.Length == 0;
            }
        }
        public static void ResetForTests() { lock (gate) availability = null; }

        public static void Startup() { lock (gate) { Check(MFStartup(MF_VERSION, 0), "MFStartup"); refs++; } }
        public static void Shutdown() { lock (gate) { if (refs > 0) { refs--; MFShutdown(); } } }

        public static IMFAttributes NewType() { object o; Check(MFCreateMediaType(out o), "MFCreateMediaType"); return (IMFAttributes)o; }
        public static IMFAttributes NewAttributes(int n = 4) { IMFAttributes a; Check(MFCreateAttributes(out a, n), "MFCreateAttributes"); return a; }

        public static IMFSourceReader OpenReader(string path, bool videoProcessing)
        {
            IMFAttributes a = NewAttributes();
            if (videoProcessing) { Guid k = SOURCE_READER_ENABLE_ADVANCED_VIDEO_PROCESSING; a.SetUINT32(ref k, 1); }
            IMFSourceReader r;
            Check(MFCreateSourceReaderFromURL(path, a, out r), "apertura con Media Foundation");
            return r;
        }

        public static bool MoovFirst = false;
        public static IMFSinkWriter OpenMp4Writer(string path)
        {
            IMFAttributes a = NewAttributes();
            Guid k = TRANSCODE_CONTAINERTYPE, v = ContainerMPEG4; a.SetGUID(ref k, ref v);
            k = SINK_WRITER_DISABLE_THROTTLING; a.SetUINT32(ref k, 1);
            if (MoovFirst) { k = MPEG4SINK_MOOV_BEFORE_MDAT; a.SetUINT32(ref k, 1); }
            IMFSinkWriter w;
            Check(MFCreateSinkWriterFromURL(path, IntPtr.Zero, a, out w), "creazione del file MP4 con Media Foundation");
            return w;
        }

        public static IMFSample NewSample(byte[] data, int len, long time, long dur)
        {
            IMFMediaBuffer b; Check(MFCreateMemoryBuffer(Math.Max(1, len), out b), "MFCreateMemoryBuffer");
            IntPtr p; int max, cur;
            Check(b.Lock(out p, out max, out cur), "Lock");
            Marshal.Copy(data, 0, p, len);
            b.Unlock();
            b.SetCurrentLength(len);
            IMFSample s; Check(MFCreateSample(out s), "MFCreateSample");
            s.AddBuffer(b);
            s.SetSampleTime(time);
            s.SetSampleDuration(dur);
            Marshal.ReleaseComObject(b);
            return s;
        }

        public static byte[] SampleBytes(IMFSample s)
        {
            IMFMediaBuffer b; Check(s.ConvertToContiguousBuffer(out b), "ConvertToContiguousBuffer");
            try
            {
                IntPtr p; int max, cur;
                Check(b.Lock(out p, out max, out cur), "Lock");
                byte[] r = new byte[cur];
                Marshal.Copy(p, r, 0, cur);
                b.Unlock();
                return r;
            }
            finally { Marshal.ReleaseComObject(b); }
        }

        // Aiuti sugli attributi
        public static int U32(IMFAttributes a, Guid k, int def = -1) { int v; return a.GetUINT32(ref k, out v) >= 0 ? v : def; }
        public static long U64(IMFAttributes a, Guid k, long def = -1) { long v; return a.GetUINT64(ref k, out v) >= 0 ? v : def; }
        public static Guid Gd(IMFAttributes a, Guid k) { Guid v; return a.GetGUID(ref k, out v) >= 0 ? v : Guid.Empty; }
        public static byte[] Blob(IMFAttributes a, Guid k)
        {
            int n; if (a.GetBlobSize(ref k, out n) < 0) return null;
            byte[] b = new byte[n]; int got; if (a.GetBlob(ref k, b, n, out got) < 0) return null; return b;
        }
        public static void SetU32(IMFAttributes a, Guid k, int v) { Check(a.SetUINT32(ref k, v), "SetUINT32"); }
        public static void SetU64(IMFAttributes a, Guid k, long v) { Check(a.SetUINT64(ref k, v), "SetUINT64"); }
        public static void SetGd(IMFAttributes a, Guid k, Guid v) { Check(a.SetGUID(ref k, ref v), "SetGUID"); }
        public static void SetPair(IMFAttributes a, Guid k, int hi, int lo) { SetU64(a, k, ((long)hi << 32) | (uint)lo); }
        public static void Pair(IMFAttributes a, Guid k, out int hi, out int lo) { long v = U64(a, k, 0); hi = (int)(v >> 32); lo = (int)(v & 0xFFFFFFFF); }

        // Durata (100 ns) dalla presentazione; -1 se non disponibile.
        public static long Duration(IMFSourceReader r)
        {
            IntPtr pv = Marshal.AllocCoTaskMem(24);
            try
            {
                for (int i = 0; i < 24; i++) Marshal.WriteByte(pv, i, 0);
                Guid k = PD_DURATION;
                if (r.GetPresentationAttribute(MEDIASOURCE, ref k, pv) < 0) return -1;
                short vt = Marshal.ReadInt16(pv);
                if (vt != 21) return -1;   // VT_UI8
                return Marshal.ReadInt64(pv, 8);
            }
            finally { Marshal.FreeCoTaskMem(pv); }
        }

        public static void Release(object o) { if (o != null && Marshal.IsComObject(o)) Marshal.ReleaseComObject(o); }
    }
}

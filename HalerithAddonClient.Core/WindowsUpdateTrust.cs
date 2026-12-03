using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace HalerithAddonClient.Core;

public static class WindowsUpdateTrust
{
    private static readonly string[] PublisherCertificates = ["18A2C7442AD215FE00E3A8FD06AAC12E4BFE6DF9E043831B10D6E9D43F5D8CA8"];
    public const string UpgradeCode = "{A68D7B8E-4982-43D9-96B3-8AB4CA3CC27D}";
    public const string HelperName = "HalerithAddonClient.UpdateHelper.exe";

    public static FileStream VerifyHelper(string path)
    {
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            VerifyAuthenticode(path, file);
            var identity = FileVersionInfo.GetVersionInfo(path);
            if (identity.ProductName != "Halerith Addon Client Update Helper"
                || identity.OriginalFilename != "HalerithAddonClient.UpdateHelper.dll")
                throw new InvalidDataException("Unexpected Windows update helper identity.");
            return file;
        }
        catch { file.Dispose(); throw; }
    }

    public static FileStream VerifyMsi(string path, string expectedVersion, string? installedVersion = null)
    {
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            VerifyAuthenticode(path, file);
            RequireMsiIdentity(ReadMsiMetadata(path), expectedVersion, installedVersion);
            return file;
        }
        catch { file.Dispose(); throw; }
    }

    internal static Version ReadVersion(string? value)
    {
        if (!Version.TryParse(value, out var version)) throw new InvalidDataException("Invalid Windows update version.");
        return new Version(version.Major, version.Minor, Math.Max(0, version.Build), Math.Max(0, version.Revision));
    }

    internal static void RequireMsiIdentity(IReadOnlyDictionary<string, string> metadata, string expectedVersion, string? installedVersion)
    {
        if (metadata["ProductName"] != "Halerith Addon Client" || metadata["Manufacturer"] != "Halerith"
            || !string.Equals(metadata["UpgradeCode"], UpgradeCode, StringComparison.OrdinalIgnoreCase)
            || metadata["HALERITH_ARCH"] != "x64" || metadata["HALERITH_PACKAGE"] != "1")
            throw new InvalidDataException("The MSI does not match the Halerith product and architecture.");
        var actual = ReadVersion(metadata["ProductVersion"]);
        if (actual != ReadVersion(expectedVersion) || (installedVersion is not null && actual <= ReadVersion(installedVersion)))
            throw new InvalidDataException("The MSI version is unexpected or is not newer than the installed Client.");
    }

    public static Dictionary<string, string> ReadMsiMetadata(string path)
    {
        if (MsiOpenDatabase(path, IntPtr.Zero, out var database) != 0)
            throw new InvalidDataException("Unable to open the Windows Installer database.");
        try
        {
            var result = new Dictionary<string, string>();
            foreach (var name in new[] { "ProductName", "Manufacturer", "UpgradeCode", "ProductVersion", "HALERITH_ARCH", "HALERITH_PACKAGE" })
            {
                if (MsiDatabaseOpenView(database, "SELECT " + '\u0060' + "Value" + '\u0060' + " FROM " + '\u0060' + "Property" + '\u0060' + " WHERE " + '\u0060' + "Property" + '\u0060' + " = '" + name + "'", out var view) != 0)
                    throw new InvalidDataException("Unable to read MSI properties.");
                try
                {
                    if (MsiViewExecute(view, 0) != 0 || MsiViewFetch(view, out var record) != 0)
                        throw new InvalidDataException($"Missing MSI property {name}.");
                    try
                    {
                        var value = new System.Text.StringBuilder(1024); uint length = 1024;
                        if (MsiRecordGetString(record, 1, value, ref length) != 0) throw new InvalidDataException("Invalid MSI property.");
                        result[name] = value.ToString();
                    }
                    finally { MsiCloseHandle(record); }
                }
                finally { MsiCloseHandle(view); }
            }
            return result;
        }
        finally { MsiCloseHandle(database); }
    }

    [DllImport("msi.dll", CharSet = CharSet.Unicode, EntryPoint = "MsiOpenDatabaseW")]
    private static extern uint MsiOpenDatabase(string path, IntPtr persistence, out uint database);
    [DllImport("msi.dll", CharSet = CharSet.Unicode, EntryPoint = "MsiDatabaseOpenViewW")]
    private static extern uint MsiDatabaseOpenView(uint database, string query, out uint view);
    [DllImport("msi.dll")] private static extern uint MsiViewExecute(uint view, uint record);
    [DllImport("msi.dll")] private static extern uint MsiViewFetch(uint view, out uint record);
    [DllImport("msi.dll", CharSet = CharSet.Unicode, EntryPoint = "MsiRecordGetStringW")]
    private static extern uint MsiRecordGetString(uint record, uint field, System.Text.StringBuilder value, ref uint length);
    [DllImport("msi.dll")] private static extern uint MsiCloseHandle(uint handle);

    internal static void VerifyAuthenticode(string path, FileStream file)
    {
        var info = new WinTrustFileInfo
        {
            Size = (uint)Marshal.SizeOf<WinTrustFileInfo>(), Path = path,
            Handle = file.SafeFileHandle.DangerousGetHandle()
        };
        var infoPointer = Marshal.AllocHGlobal(Marshal.SizeOf<WinTrustFileInfo>());
        Marshal.StructureToPtr(info, infoPointer, false);
        var data = new WinTrustData
        {
            Size = (uint)Marshal.SizeOf<WinTrustData>(), UiChoice = 2, UnionChoice = 1,
            FileInfo = infoPointer, StateAction = 1,
            // Online/cached chain revocation except root; Windows evaluates trusted timestamps.
            ProviderFlags = 0x80 | 0x2000
        };
        var action = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
        try
        {
            var status = WinVerifyTrust(new IntPtr(-1), ref action, ref data);
            if (status != 0)
                throw new InvalidDataException($"Windows could not verify the update signature (0x{status:X8}). Retry when certificate validation is available.");
            // Read the signer from the VERIFIED provider state, not an independently parsed signature.
            var provider = WTHelperProvDataFromStateData(data.StateData);
            var signer = provider == IntPtr.Zero ? IntPtr.Zero : WTHelperGetProvSignerFromChain(provider, 0, false, 0);
            var certificate = signer == IntPtr.Zero ? IntPtr.Zero : WTHelperGetProvCertFromChain(signer, 0);
            if (certificate == IntPtr.Zero)
                throw new InvalidDataException("The update has no verified publisher certificate.");
            var context = Marshal.PtrToStructure<ProviderCertificate>(certificate).Certificate;
            using var x509 = new X509Certificate2(context);
            if (!PublisherCertificates.Contains(x509.GetCertHashString(HashAlgorithmName.SHA256), StringComparer.Ordinal))
                throw new InvalidDataException("The update was not signed by an approved Halerith publisher certificate.");
        }
        finally
        {
            data.StateAction = 2;
            WinVerifyTrust(new IntPtr(-1), ref action, ref data);
            Marshal.DestroyStructure<WinTrustFileInfo>(infoPointer);
            Marshal.FreeHGlobal(infoPointer);
            GC.KeepAlive(file);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WinTrustFileInfo
    {
        public uint Size;
        [MarshalAs(UnmanagedType.LPWStr)] public string Path;
        public IntPtr Handle;
        public IntPtr KnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinTrustData
    {
        public uint Size;
        public IntPtr PolicyCallback, SipClient;
        public uint UiChoice, RevocationChecks, UnionChoice;
        public IntPtr FileInfo;
        public uint StateAction;
        public IntPtr StateData, UrlReference;
        public uint ProviderFlags, UiContext;
        public IntPtr SignatureSettings;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProviderCertificate
    {
        public uint Size;
        public IntPtr Certificate;
    }

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern int WinVerifyTrust(IntPtr window, ref Guid action, ref WinTrustData data);
    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperProvDataFromStateData(IntPtr state);
    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperGetProvSignerFromChain(IntPtr provider, uint signer,
        [MarshalAs(UnmanagedType.Bool)] bool counterSigner, uint counterSignerIndex);
    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperGetProvCertFromChain(IntPtr signer, uint index);
}

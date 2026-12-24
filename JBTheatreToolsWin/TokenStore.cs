using System.Runtime.InteropServices;
using System.Text;

namespace JBTheatreTools;

/// <summary>
/// Stores the GitHub PAT — and the download-server passphrase — in the Windows Credential Manager
/// (generic credentials, separate targets). Neither secret is ever written to disk in plaintext or
/// logged.
/// </summary>
public static class TokenStore
{
    private const string Target = "JBTheatreTools/github-pat";
    private const string ServerTarget = "JBTheatreTools/server-pass";
    private const string TriggerTarget = "JBTheatreTools/web-trigger";

    public static string? Load() => LoadFrom(Target);
    public static bool Save(string token) => SaveTo(Target, "github-pat", token);
    public static bool Clear() => DeleteFrom(Target);

    /// <summary>Download-server suite passphrase (server auth mode).</summary>
    public static string? LoadServerPass() => LoadFrom(ServerTarget);
    public static bool SaveServerPass(string pass) => SaveTo(ServerTarget, "server-pass", pass);
    public static bool ClearServerPass() => DeleteFrom(ServerTarget);

    /// <summary>The Dashboard web trigger's shared word (a button must send it when one is set). Never shown back.</summary>
    public static string? LoadTriggerToken() => LoadFrom(TriggerTarget);
    public static bool SaveTriggerToken(string word) => SaveTo(TriggerTarget, "web-trigger", word);
    public static bool ClearTriggerToken() => DeleteFrom(TriggerTarget);

    // The same three as Credential Manager answers: one it can't hand over is told apart from none saved (a backup names it).
    public static SecretRead Read() => ReadFrom(Target);
    public static SecretRead ReadServerPass() => ReadFrom(ServerTarget);
    public static SecretRead ReadTriggerToken() => ReadFrom(TriggerTarget);

    /// <summary>True when it was removed, or there was none to remove; false when Credential Manager refused (it is
    /// still there). Save and the Clear calls answer the same way, so Settings never says it changed what it didn't.</summary>
    private static bool DeleteFrom(string target) =>
        CredDeleteW(target, CRED_TYPE.GENERIC, 0) || Marshal.GetLastWin32Error() == SecretRead.ErrorNotFound;

    private static string? LoadFrom(string target) => ReadFrom(target).Value;

    private static SecretRead ReadFrom(string target)
    {
        if (!CredReadW(target, CRED_TYPE.GENERIC, 0, out var handle)) return SecretRead.Decode(false, Marshal.GetLastWin32Error(), null);
        try
        {
            var cred = Marshal.PtrToStructure<CREDENTIAL>(handle);
            if (cred.CredentialBlob == IntPtr.Zero || cred.CredentialBlobSize == 0) return SecretRead.Decode(true, 0, null);
            var bytes = new byte[cred.CredentialBlobSize];
            Marshal.Copy(cred.CredentialBlob, bytes, 0, (int)cred.CredentialBlobSize);
            return SecretRead.Decode(true, 0, bytes);
        }
        finally
        {
            CredFree(handle);
        }
    }

    private static bool SaveTo(string target, string userName, string secret)
    {
        var blob = Encoding.UTF8.GetBytes(secret);
        var blobPtr = Marshal.AllocHGlobal(blob.Length);
        try
        {
            Marshal.Copy(blob, 0, blobPtr, blob.Length);
            var cred = new CREDENTIAL
            {
                Type = CRED_TYPE.GENERIC,
                TargetName = target,
                CredentialBlob = blobPtr,
                CredentialBlobSize = (uint)blob.Length,
                Persist = CRED_PERSIST.LocalMachine,
                UserName = userName,
            };
            return CredWriteW(ref cred, 0);
        }
        finally
        {
            Marshal.FreeHGlobal(blobPtr);
        }
    }

    private enum CRED_TYPE : uint { GENERIC = 1 }
    private enum CRED_PERSIST : uint { Session = 1, LocalMachine = 2, Enterprise = 3 }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CREDENTIAL
    {
        public uint Flags;
        public CRED_TYPE Type;
        public string TargetName;
        public string? Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public CRED_PERSIST Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias;
        public string UserName;
    }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CredWriteW(ref CREDENTIAL credential, uint flags);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CredReadW(string target, CRED_TYPE type, int reservedFlag, out IntPtr credentialPtr);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CredFree(IntPtr cred);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CredDeleteW(string target, CRED_TYPE type, int flags);
}

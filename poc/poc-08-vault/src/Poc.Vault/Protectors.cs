using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;

namespace Poc.Vault;

/// <summary>Protects the master key at rest (ADR-012). Wrap may need only public material; Unwrap needs the
/// protected secret (the CNG private key, the DPAPI master key, the file).</summary>
public interface IProtector : IDisposable
{
    string Kind { get; }
    byte[] Wrap(byte[] plaintext);
    byte[] Unwrap(byte[] wrapped);
}

/// <summary>Option A (recommended): a persisted CNG RSA machine key, not exportable, whose DACL grants use
/// only to the core's service account and SYSTEM; software KSP (RSA 3072) or TPM (RSA 2048). Wrapping uses
/// RSA-OAEP with SHA-256 and needs only the public key, recorded in the vault at creation.</summary>
public sealed class CngRsaProtector : IProtector
{
    public const string SoftwareProvider = "Microsoft Software Key Storage Provider";
    public const string PlatformProvider = "Microsoft Platform Crypto Provider";
    const CngPropertyOptions DaclSecurityInformation = (CngPropertyOptions)4;
    static readonly RSAEncryptionPadding Padding = RSAEncryptionPadding.OaepSHA256;

    readonly CngKey? _key;
    readonly RSA _rsa;
    public string Kind { get; }
    public string KeyName { get; }
    public string Provider { get; }
    public byte[] Spki { get; }

    CngRsaProtector(string kind, string name, string provider, CngKey? key, RSA rsa)
    { Kind = kind; KeyName = name; Provider = provider; _key = key; _rsa = rsa; Spki = rsa.ExportSubjectPublicKeyInfo(); }

    public static string Sddl(string serviceAccount)
    {
        if (!serviceAccount.Contains('\\')) serviceAccount = @"NT SERVICE\" + serviceAccount;
        var sid = new NTAccount(serviceAccount).Translate(typeof(SecurityIdentifier)).Value;
        // Owner Administrators (can rewrite the DACL: administrators are inside the trust boundary), SYSTEM
        // full control, the service account full control (use, and delete when retired, as in ADR-010).
        return $"O:BAG:SYD:P(A;;GA;;;SY)(A;;GA;;;{sid})";
    }

    public static CngRsaProtector Create(string name, bool tpm, string serviceAccount)
    {
        var provider = tpm ? PlatformProvider : SoftwareProvider;
        var sd = new RawSecurityDescriptor(Sddl(serviceAccount));
        var bytes = new byte[sd.BinaryLength];
        sd.GetBinaryForm(bytes, 0);
        var p = new CngKeyCreationParameters
        {
            Provider = new CngProvider(provider),
            KeyCreationOptions = CngKeyCreationOptions.MachineKey,
            KeyUsage = CngKeyUsages.Decryption,
        };
        if (!tpm) p.ExportPolicy = CngExportPolicies.None;
        p.Parameters.Add(new CngProperty("Length", BitConverter.GetBytes(tpm ? 2048 : 3072), CngPropertyOptions.None));
        p.Parameters.Add(new CngProperty("Security Descr", bytes, DaclSecurityInformation));
        var key = CngKey.Create(CngAlgorithm.Rsa, name, p);
        return new CngRsaProtector(tpm ? "cng-tpm" : "cng", name, provider, key, new RSACng(key));
    }

    public static CngRsaProtector Open(string kind, string name, string provider)
    {
        var key = CngKey.Open(name, new CngProvider(provider), CngKeyOpenOptions.MachineKey | CngKeyOpenOptions.Silent);
        return new CngRsaProtector(kind, name, provider, key, new RSACng(key));
    }

    /// <summary>Wrap-only handle from the recorded public key (what the administrator's CLI holds).</summary>
    public static CngRsaProtector PublicOnly(string kind, string name, string provider, byte[] spki)
    {
        var rsa = RSA.Create();
        rsa.ImportSubjectPublicKeyInfo(spki, out _);
        return new CngRsaProtector(kind, name, provider, null, rsa);
    }

    public static void Delete(string name, string provider)
    {
        using var k = CngKey.Open(name, new CngProvider(provider), CngKeyOpenOptions.MachineKey | CngKeyOpenOptions.Silent);
        k.Delete();
    }

    public byte[] Wrap(byte[] plaintext) => _rsa.Encrypt(plaintext, Padding);
    public byte[] Unwrap(byte[] wrapped) => _rsa.Decrypt(wrapped, Padding);

    public string DaclSddl() => _key is null ? "" :
        new RawSecurityDescriptor(_key.GetProperty("Security Descr", DaclSecurityInformation).GetValue()!, 0)
            .GetSddlForm(AccessControlSections.Access | AccessControlSections.Owner);

    public IEnumerable<(string how, string result)> TryExports()
    {
        if (_key is null) yield break;
        foreach (var fmt in new[] { CngKeyBlobFormat.GenericPrivateBlob, CngKeyBlobFormat.Pkcs8PrivateBlob, CngKeyBlobFormat.OpaqueTransportBlob })
            yield return ($"CngKey.Export({fmt.Format})", Try(() => _key.Export(fmt)));
        yield return ("RSA.ExportParameters(true)", Try(() => _rsa.ExportParameters(true).D!));
        yield return ("RSA.ExportPkcs8PrivateKey()", Try(() => _rsa.ExportPkcs8PrivateKey()));
        yield return ("ExportPolicy", _key.ExportPolicy.ToString());
        static string Try(Func<byte[]> f)
        {
            try { return $"EXPORTED {f().Length} bytes"; }
            catch (Exception e) { return $"refused: {e.GetType().Name}"; }
        }
    }

    public void Dispose() { _rsa.Dispose(); _key?.Dispose(); }
}

/// <summary>Options B and C (DPAPI through crypt32, no package). Machine scope: any account on the machine can
/// unprotect a blob it can read. User scope: only the account that protected it (here, the core's service).</summary>
public sealed class DpapiProtector : IProtector
{
    const int CRYPTPROTECT_UI_FORBIDDEN = 0x1, CRYPTPROTECT_LOCAL_MACHINE = 0x4;
    static readonly byte[] Entropy = "automatrpa-vault-poc08"u8.ToArray();
    readonly bool _machine;
    public DpapiProtector(bool machine) { _machine = machine; }
    public string Kind => _machine ? "dpapi-machine" : "dpapi-user";

    [StructLayout(LayoutKind.Sequential)] struct Blob { public int Size; public IntPtr Data; }
    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CryptProtectData(ref Blob input, string? desc, ref Blob entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);
    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CryptUnprotectData(ref Blob input, IntPtr desc, ref Blob entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);
    [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr p);

    public byte[] Wrap(byte[] plaintext) => Call(plaintext, true);
    public byte[] Unwrap(byte[] wrapped) => Call(wrapped, false);

    byte[] Call(byte[] data, bool protect)
    {
        var hIn = GCHandle.Alloc(data, GCHandleType.Pinned);
        var hEnt = GCHandle.Alloc(Entropy, GCHandleType.Pinned);
        try
        {
            var input = new Blob { Size = data.Length, Data = hIn.AddrOfPinnedObject() };
            var ent = new Blob { Size = Entropy.Length, Data = hEnt.AddrOfPinnedObject() };
            var flags = CRYPTPROTECT_UI_FORBIDDEN | (_machine ? CRYPTPROTECT_LOCAL_MACHINE : 0);
            var ok = protect
                ? CryptProtectData(ref input, "automatrpa-vault", ref ent, IntPtr.Zero, IntPtr.Zero, flags, out var output)
                : CryptUnprotectData(ref input, IntPtr.Zero, ref ent, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, out output);
            if (!ok) throw new CryptographicException($"DPAPI {(protect ? "protect" : "unprotect")} failed: Win32 {Marshal.GetLastWin32Error()}");
            var result = new byte[output.Size];
            Marshal.Copy(output.Data, result, 0, output.Size);
            if (!protect) { var zero = new byte[output.Size]; Marshal.Copy(zero, 0, output.Data, output.Size); }
            LocalFree(output.Data);
            return result;
        }
        finally { hIn.Free(); hEnt.Free(); }
    }

    public void Dispose() { }
}

/// <summary>Linux stand-in (test only): an AES-256 key in a 0600 file, AES-GCM wrapping. Never the product.</summary>
public sealed class FileProtector : IProtector
{
    readonly byte[] _key;
    public string Kind => "file";
    FileProtector(byte[] key) { _key = key; }
    public static FileProtector Create(string path)
    {
        var k = RandomNumberGenerator.GetBytes(32);
        File.WriteAllBytes(path, k);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return new FileProtector(k);
    }
    public static FileProtector Open(string path) => new(File.ReadAllBytes(path));
    public byte[] Wrap(byte[] plaintext) => Gcm.Seal(_key, plaintext, "arp-vault/1|file-protector"u8);
    public byte[] Unwrap(byte[] wrapped) => Gcm.Open(_key, wrapped, "arp-vault/1|file-protector"u8);
    public void Dispose() => CryptographicOperations.ZeroMemory(_key);
}

/// <summary>AES-256-GCM with a random 96-bit nonce; blob = nonce | ciphertext | tag.</summary>
public static class Gcm
{
    public const int NonceSize = 12, TagSize = 16;
    public static byte[] Seal(ReadOnlySpan<byte> key, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> aad)
    {
        var blob = new byte[NonceSize + plaintext.Length + TagSize];
        var nonce = blob.AsSpan(0, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using var g = new AesGcm(key, TagSize);
        g.Encrypt(nonce, plaintext, blob.AsSpan(NonceSize, plaintext.Length), blob.AsSpan(NonceSize + plaintext.Length), aad);
        return blob;
    }
    public static byte[] Open(ReadOnlySpan<byte> key, ReadOnlySpan<byte> blob, ReadOnlySpan<byte> aad)
    {
        if (blob.Length < NonceSize + TagSize) throw new CryptographicException("blob too short");
        var n = blob.Length - NonceSize - TagSize;
        var pt = new byte[n];
        using var g = new AesGcm(key, TagSize);
        g.Decrypt(blob[..NonceSize], blob.Slice(NonceSize, n), blob[(NonceSize + n)..], pt, aad);
        return pt;
    }
}

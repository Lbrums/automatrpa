using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;

namespace AutomatRpa.Platform.Windows;

/// <summary>The slot passwords of the agent (ADR-006, rule 1): each protected with DPAPI in the scope of the account
/// that runs this process (the agent's), in one file listed only for that account, SYSTEM and the administrators.
/// A password never appears in clear text in the file, and is handed out only as a buffer the caller zeroes.
/// Each blob is bound to its slot's name, so a blob moved to another slot does not open. A slot keeps its previous
/// password until <see cref="Commit"/>, so a rotation interrupted between the store and the account still logs on
/// (<see cref="LogOn"/>).</summary>
/// <remarks>DPAPI in the user scope, never the machine scope, which opens for every local account, the slots
/// included (ADR-012).</remarks>
public sealed class SlotPasswordStore
{
    private const int CryptProtectUiForbidden = 0x1;
    private const int LogonFailure = 1326;
    private const int FormatVersion = 1;

    private readonly string path;
    private readonly Lock gate = new();

    /// <param name="path">The file; its folder must exist.</param>
    public SlotPasswordStore(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        this.path = Path.GetFullPath(path);
    }

    /// <summary>The slots that have a password in the store.</summary>
    public IReadOnlyList<string> Names
    {
        get
        {
            lock (gate)
            {
                return [.. Read().Select(p => p.Key).Order(StringComparer.OrdinalIgnoreCase)];
            }
        }
    }

    /// <summary>Stores <paramref name="password"/> as the slot's current password. The one it replaces becomes the
    /// previous one until <see cref="Commit"/>; when a rotation is already pending, the previous one stays, since it
    /// is the last password the account took.</summary>
    public void Save(string name, ReadOnlySpan<char> password)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (password.IsEmpty)
        {
            throw new ArgumentException("a slot password is not empty", nameof(password));
        }

        lock (gate)
        {
            var slots = Read();
            var entry = new JsonObject { ["current"] = Convert.ToBase64String(Protect(name, password)) };
            // The previous password is the last one the account took. While a rotation is pending it stays: the
            // current one being replaced was never committed, so the account may not carry it.
            if (slots[name] is JsonObject old && (old["previous"] ?? old["current"]) is { } kept)
            {
                entry["previous"] = kept.DeepClone();
            }

            slots[name] = entry;
            Write(slots);
        }
    }

    /// <summary>Forgets the slot's previous password, once the account carries the current one.</summary>
    /// <exception cref="KeyNotFoundException">The slot is not in the store.</exception>
    public void Commit(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        lock (gate)
        {
            var slots = Read();
            if (slots[name] is not JsonObject entry)
            {
                throw new KeyNotFoundException($"the slot {name} has no password in the store");
            }

            if (entry.Remove("previous"))
            {
                Write(slots);
            }
        }
    }

    /// <summary>Forgets the slot; nothing happens when it is not in the store.</summary>
    public void Remove(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        lock (gate)
        {
            var slots = Read();
            if (slots.Remove(name))
            {
                Write(slots);
            }
        }
    }

    /// <summary>The slot's current password, or null; the caller zeroes it.</summary>
    /// <exception cref="CryptographicException">The blob does not open here: another account, another machine, or
    /// another slot's blob.</exception>
    public char[]? Current(string name) => Load(name, "current");

    /// <summary>The slot's previous password, kept during a rotation, or null; the caller zeroes it.</summary>
    public char[]? Previous(string name) => Load(name, "previous");

    /// <summary>Logs the slot on with its current password, or with the previous one when a rotation stopped before
    /// the account took the current one.</summary>
    /// <exception cref="KeyNotFoundException">The slot is not in the store.</exception>
    /// <exception cref="Win32Exception">The logon was refused with both.</exception>
    public SlotAccount LogOn(string name)
    {
        var current = Current(name) ?? throw new KeyNotFoundException($"the slot {name} has no password in the store");
        try
        {
            return SlotAccount.LogOn(name, current);
        }
        catch (Win32Exception e) when (e.NativeErrorCode == LogonFailure && Previous(name) is { } previous)
        {
            try
            {
                return SlotAccount.LogOn(name, previous);
            }
            finally
            {
                Array.Clear(previous);
            }
        }
        finally
        {
            Array.Clear(current);
        }
    }

    /// <summary>Logs the slot on with its current password only and, when the account takes it, forgets the
    /// previous one (the commit of DEC-97). False when the account does not take the current password.</summary>
    /// <exception cref="KeyNotFoundException">The slot is not in the store.</exception>
    public bool CommitIfLogsOn(string name)
    {
        var current = Current(name) ?? throw new KeyNotFoundException($"the slot {name} has no password in the store");
        try
        {
            SlotAccount.LogOn(name, current).Dispose();
        }
        catch (Win32Exception e) when (e.NativeErrorCode == LogonFailure)
        {
            return false;
        }
        finally
        {
            Array.Clear(current);
        }

        Commit(name);
        return true;
    }

    /// <summary>Runs <paramref name="action"/> as this process's own account, whatever token the calling thread
    /// carries: the file and the DPAPI scope are the agent's (ADR-006, rule 1), never a caller's.</summary>
    private static T AsProcess<T>(Func<T> action) => WindowsIdentity.RunImpersonated(SafeAccessTokenHandle.InvalidHandle, action);

    private char[]? Load(string name, string which)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        string? blob;
        lock (gate)
        {
            blob = (string?)Read()[name]?[which];
        }

        return blob is null ? null : Unprotect(name, Convert.FromBase64String(blob));
    }

    private JsonObject Read() => AsProcess(ReadFile);

    private JsonObject ReadFile()
    {
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(path);
        }
        catch (FileNotFoundException)
        {
            // Only a missing file is an empty store: a file this account cannot read is an error, never empty.
            return new JsonObject(new JsonNodeOptions { PropertyNameCaseInsensitive = true });
        }

        var root = JsonNode.Parse(bytes, new JsonNodeOptions { PropertyNameCaseInsensitive = true }) as JsonObject;
        if (root?["version"]?.GetValue<int>() != FormatVersion || root["slots"] is not JsonObject slots)
        {
            throw new InvalidDataException($"{path} is not a slot password store of version {FormatVersion}");
        }

        root.Remove("slots");
        return slots;
    }

    /// <summary>Writes a new file with the protected list from its creation, then moves it over the old one, so the
    /// store is never half written nor open to anyone else.</summary>
    private void Write(JsonObject slots) => AsProcess(() =>
    {
        WriteFile(slots);
        return true;
    });

    private void WriteFile(JsonObject slots)
    {
        var bytes = Encoding.UTF8.GetBytes(new JsonObject { ["version"] = FormatVersion, ["slots"] = slots }.ToJsonString());
        var temporary = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            using (var file = new FileInfo(temporary).Create(FileMode.CreateNew, FileSystemRights.Write, FileShare.None, 4096, FileOptions.WriteThrough, Security()))
            {
                file.Write(bytes);
            }

            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    /// <summary>Full control for this account, SYSTEM and the administrators; nothing inherited.</summary>
    internal static FileSecurity Security()
    {
        using var self = WindowsIdentity.GetCurrent();
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in new[]
                 {
                     self.User!,
                     new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                     new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                 }.Distinct())
        {
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
        }

        return security;
    }

    /// <summary>The entropy that binds a blob to its slot.</summary>
    private static byte[] Entropy(string name) => Encoding.UTF8.GetBytes("AutomatRPA slot password v1\0" + name.ToUpperInvariant());

    private static byte[] Protect(string name, ReadOnlySpan<char> password)
    {
        var plain = new byte[password.Length * sizeof(char)];
        try
        {
            MemoryMarshal.AsBytes(password).CopyTo(plain);
            return Dpapi(plain, Entropy(name), protect: true);
        }
        finally
        {
            Array.Clear(plain);
        }
    }

    private static char[] Unprotect(string name, byte[] blob)
    {
        var plain = Dpapi(blob, Entropy(name), protect: false);
        try
        {
            var password = new char[plain.Length / sizeof(char)];
            MemoryMarshal.Cast<byte, char>(plain).CopyTo(password);
            return password;
        }
        finally
        {
            Array.Clear(plain);
        }
    }

    private static byte[] Dpapi(byte[] data, byte[] entropy, bool protect) => AsProcess(() => DpapiCall(data, entropy, protect));

    internal static byte[] DpapiCall(byte[] data, byte[] entropy, bool protect)
    {
        var input = Marshal.AllocHGlobal(Math.Max(1, data.Length));
        var salt = Marshal.AllocHGlobal(entropy.Length);
        try
        {
            Marshal.Copy(data, 0, input, data.Length);
            Marshal.Copy(entropy, 0, salt, entropy.Length);
            var inBlob = new DataBlob { Size = data.Length, Data = input };
            var saltBlob = new DataBlob { Size = entropy.Length, Data = salt };
            var ok = protect
                ? CryptProtectData(ref inBlob, null, ref saltBlob, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out var outBlob)
                : CryptUnprotectData(ref inBlob, IntPtr.Zero, ref saltBlob, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outBlob);
            if (!ok)
            {
                throw new CryptographicException(Marshal.GetLastPInvokeError());
            }

            try
            {
                var result = new byte[outBlob.Size];
                Marshal.Copy(outBlob.Data, result, 0, outBlob.Size);
                return result;
            }
            finally
            {
                Zero(outBlob.Data, outBlob.Size);
                LocalFree(outBlob.Data);
            }
        }
        finally
        {
            Zero(input, data.Length);
            Marshal.FreeHGlobal(input);
            Marshal.FreeHGlobal(salt);
        }
    }

    private static void Zero(IntPtr memory, int length)
    {
        for (var i = 0; i < length; i++)
        {
            Marshal.WriteByte(memory, i, 0);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref DataBlob dataIn, string? description, ref DataBlob entropy, IntPtr reserved, IntPtr prompt, int flags, out DataBlob dataOut);

    [DllImport("crypt32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref DataBlob dataIn, IntPtr description, ref DataBlob entropy, IntPtr reserved, IntPtr prompt, int flags, out DataBlob dataOut);

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr LocalFree(IntPtr memory);
}

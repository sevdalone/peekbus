using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Peekbus.Platform;

public interface ISecretStore
{
    void Save(string id, string secret);
    string Read(string id);
    void Delete(string id);
}

public sealed class SecretStoreException(string message) : Exception(message);

public static class SecretStore
{
    public static ISecretStore ForThisSystem() =>
        OperatingSystem.IsMacOS() ? new MacKeychain()
        : OperatingSystem.IsWindows() ? new WindowsCredentials()
        : new LinuxSecretService();
}

internal sealed partial class MacKeychain : ISecretStore
{
    private const string Security = "/System/Library/Frameworks/Security.framework/Security";
    private const int NotFound = -25300;
    private static readonly byte[] Service = "Peekbus"u8.ToArray();

    public void Save(string id, string secret)
    {
        Delete(id);
        var account = Encoding.UTF8.GetBytes(id);
        var value = Encoding.UTF8.GetBytes(secret);
        Check(SecKeychainAddGenericPassword(0, Service.Length, Service, account.Length, account, value.Length, value, 0));
        CryptographicZero(value);
    }

    public string Read(string id)
    {
        var account = Encoding.UTF8.GetBytes(id);
        Check(SecKeychainFindGenericPassword(0, Service.Length, Service, account.Length, account, out var length, out var data, out var item));
        try
        {
            return Marshal.PtrToStringUTF8(data, length);
        }
        finally
        {
            SecKeychainItemFreeContent(0, data);
            CFRelease(item);
        }
    }

    public void Delete(string id)
    {
        var account = Encoding.UTF8.GetBytes(id);
        var status = SecKeychainFindGenericPassword(0, Service.Length, Service, account.Length, account, out _, out var data, out var item);
        if (status == NotFound) return;
        Check(status);
        SecKeychainItemFreeContent(0, data);
        var deleted = SecKeychainItemDelete(item);
        CFRelease(item);
        Check(deleted);
    }

    private static void CryptographicZero(byte[] value) => System.Security.Cryptography.CryptographicOperations.ZeroMemory(value);

    private static void Check(int status)
    {
        if (status != 0) throw new SecretStoreException($"macOS Keychain refused the request (code {status}). Unlock your login keychain and try again.");
    }

    [LibraryImport(Security)]
    private static partial int SecKeychainAddGenericPassword(nint keychain, int serviceLength, byte[] service, int accountLength, byte[] account, int passwordLength, byte[] password, nint item);

    [LibraryImport(Security)]
    private static partial int SecKeychainFindGenericPassword(nint keychain, int serviceLength, byte[] service, int accountLength, byte[] account, out int passwordLength, out nint password, out nint item);

    [LibraryImport(Security)]
    private static partial int SecKeychainItemFreeContent(nint attributes, nint data);

    [LibraryImport(Security)]
    private static partial int SecKeychainItemDelete(nint item);

    [LibraryImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static partial void CFRelease(nint reference);
}

internal sealed unsafe partial class WindowsCredentials : ISecretStore
{
    private const int Generic = 1;
    private const int PersistLocalMachine = 2;
    private const int NotFound = 1168;

    [StructLayout(LayoutKind.Sequential)]
    private struct Credential
    {
        public int Flags;
        public int Type;
        public char* Target;
        public char* Comment;
        public long LastWritten;
        public int BlobSize;
        public byte* Blob;
        public int Persist;
        public int AttributeCount;
        public nint Attributes;
        public char* TargetAlias;
        public char* UserName;
    }

    public void Save(string id, string secret)
    {
        var value = Encoding.UTF8.GetBytes(secret);
        fixed (char* target = Target(id))
        fixed (char* user = "Peekbus")
        fixed (byte* blob = value)
        {
            var credential = new Credential { Type = Generic, Target = target, UserName = user, Blob = blob, BlobSize = value.Length, Persist = PersistLocalMachine };
            if (!CredWriteW(&credential, 0)) throw Refused();
        }
    }

    public string Read(string id)
    {
        if (!CredReadW(Target(id), Generic, 0, out var credential)) throw Refused();
        try
        {
            return Encoding.UTF8.GetString(credential->Blob, credential->BlobSize);
        }
        finally
        {
            CredFree(credential);
        }
    }

    public void Delete(string id)
    {
        if (!CredDeleteW(Target(id), Generic, 0) && Marshal.GetLastPInvokeError() != NotFound) throw Refused();
    }

    private static string Target(string id) => $"Peekbus:{id}";
    private static SecretStoreException Refused() => new($"Windows Credential Manager refused the request (code {Marshal.GetLastPInvokeError()}).");

    [LibraryImport("advapi32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredWriteW(Credential* credential, int flags);

    [LibraryImport("advapi32", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredReadW(string target, int type, int flags, out Credential* credential);

    [LibraryImport("advapi32", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredDeleteW(string target, int type, int flags);

    [LibraryImport("advapi32")]
    private static partial void CredFree(Credential* credential);
}

internal sealed class LinuxSecretService : ISecretStore
{
    public void Save(string id, string secret) => Check(Run("store", id, secret, "--label=Peekbus"));
    public string Read(string id) => Check(Run("lookup", id));

    public void Delete(string id)
    {
        var cleared = Run("clear", id);
        if (cleared.Code != 0 && Run("search", id) != Nothing) Check(cleared);
    }

    private static readonly (int Code, string Output) Nothing = (0, "");

    private static string Check((int Code, string Output) answer) =>
        answer.Code == 0 ? answer.Output : throw new SecretStoreException("The system keyring refused the request. Unlock it and try again.");

    private static (int Code, string Output) Run(string action, string id, string input = "", params string[] options)
    {
        try
        {
            var start = new ProcessStartInfo("secret-tool", [action, .. options, "app", "peekbus", "id", id]) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            using var process = Process.Start(start) ?? throw new SecretStoreException("secret-tool did not start.");
            process.StandardInput.Write(input);
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            return (process.ExitCode, output);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            throw new SecretStoreException("Peekbus keeps secrets in the system keyring. Install libsecret-tools and try again.");
        }
    }
}

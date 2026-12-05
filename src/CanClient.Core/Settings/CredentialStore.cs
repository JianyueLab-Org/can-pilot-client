using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace CanClient.Core.Settings;

/// <summary>
/// 记住的密码只存进操作系统的凭据库，不写进 JSON、日志或命令行参数；凭据库不可用时不保存，绝不回退为明文。
/// <list type="bullet">
/// <item>Windows：先用 DPAPI（当前用户）加密，熵里混入本机 MachineGuid，再以“仅本机”方式存进凭据管理器（不随漫游配置同步）。
/// 换电脑或换系统用户解不开（密码学上绑定），解不开的条目直接删除。</item>
/// <item>macOS 登录钥匙串、Linux Secret Service：保密性来自系统凭据库本身（用登录密码加密、按系统用户隔离）。
/// 本机标识的哈希只写在条目名 / 属性里，用来认出别处拷来的条目：本程序不用它们，读不到本机条目时把它们删掉。
/// 这一层不是密码学绑定——把已解锁的钥匙串 / 密钥环导到别处再改条目名，仍能用系统工具读出。</item>
/// </list>
/// </summary>
public static class CredentialStore
{
    private const string Service = "com.jianyuelab.can-pilot.local";
    private const string Account = "network-password";
    private const string Label = "CAN Pilot 网络密码";

    /// <summary>读出本机保存的密码；没有保存（或保存的不是本机本用户写的）返回 null，凭据库不可用时抛 IOException。</summary>
    public static string? Read()
    {
        var machine = MachineId();
        string? password;
        if (OperatingSystem.IsWindows())
        {
            password = null;
            if (WinRead(Service) is { } blob)
            {
                var plain = Dpapi(blob, Entropy(machine), protect: false);
                if (plain is null) WinDelete(Service); // 别的电脑或别的用户写的，解不开就作废
                else
                {
                    try { password = Encoding.UTF8.GetString(plain); }
                    finally { CryptographicOperations.ZeroMemory(plain); }
                }
            }
        }
        else if (OperatingSystem.IsMacOS())
        {
            password = Keychain(Service, MachineAccount(machine), null, read: true);
            if (password is null) KeychainDeleteAll(Service); // 别处拷来的条目不用，删掉
        }
        else if (OperatingSystem.IsLinux())
        {
            password = SecretTool(["lookup", .. Attributes(machine)], null);
            if (password is null) SecretTool(["clear", "service", Service, "account", Account], null);
        }
        else return null;
        if (password is null) DeleteLegacy();
        return string.IsNullOrEmpty(password) ? null : password;
    }

    /// <summary>保存密码；null 或空串表示删除。凭据库不可用时抛 IOException，调用方不应改存明文。</summary>
    public static void Save(string? password)
    {
        if (string.IsNullOrEmpty(password)) { Delete(); return; }
        var machine = MachineId();
        if (OperatingSystem.IsWindows())
        {
            var plain = Encoding.UTF8.GetBytes(password);
            try { WinWrite(Service, Dpapi(plain, Entropy(machine), protect: true) ?? throw new IOException("无法加密密码。")); }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        else if (OperatingSystem.IsMacOS()) Keychain(Service, MachineAccount(machine), password, read: false);
        else if (OperatingSystem.IsLinux())
        {
            // 先清掉同名条目（包括从别的电脑拷来的），再存本机的
            SecretTool(["clear", "service", Service, "account", Account], null);
            SecretTool(["store", "--label=" + Label, .. Attributes(machine)], password);
        }
        else throw new IOException("当前平台尚未启用系统凭据保存。");
    }

    private static void Delete()
    {
        DeleteLegacy();
        if (OperatingSystem.IsWindows()) WinDelete(Service);
        else if (OperatingSystem.IsMacOS()) KeychainDeleteAll(Service);
        else if (OperatingSystem.IsLinux()) SecretTool(["clear", "service", Service, "account", Account], null);
    }

    // —— 本机标识 ——

    /// <summary>Windows MachineGuid、macOS 硬件 UUID、Linux machine-id。拿不到就不保存、也不读。</summary>
    private static string MachineId()
    {
        string? id = null;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var hklm = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine,
                    Microsoft.Win32.RegistryView.Registry64);
                using var key = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
                id = key?.GetValue("MachineGuid") as string;
            }
            else if (OperatingSystem.IsMacOS())
            {
                var uuid = new byte[16];
                var wait = new Timespec { Seconds = 5 };
                if (gethostuuid(uuid, ref wait) == 0) id = Convert.ToHexString(uuid);
            }
            else if (OperatingSystem.IsLinux())
            {
                foreach (var path in new[] { "/etc/machine-id", "/var/lib/dbus/machine-id" })
                    if (File.Exists(path) && (id = File.ReadAllText(path).Trim()).Length > 0) break;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        if (string.IsNullOrWhiteSpace(id) || id.All(c => c is '0' or '-'))
            throw new IOException("无法确定本机标识，不能保存密码。");
        return id.Trim().ToLowerInvariant();
    }

    private static byte[] Entropy(string machine) => SHA256.HashData(Encoding.UTF8.GetBytes($"{Service}|dpapi|{machine}"));

    private static string MachineTag(string machine) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{Service}|{machine}")))[..32].ToLowerInvariant();

    private static string MachineAccount(string machine) => $"{Account}@{MachineTag(machine)}";

    private static string[] Attributes(string machine) =>
        ["service", Service, "account", Account, "machine", MachineTag(machine)];

    // —— Windows：DPAPI + 凭据管理器 ——

    private const uint CredTypeGeneric = 1, CredPersistLocalMachine = 2;
    private const int ErrorNotFound = 1168, CryptProtectUiForbidden = 0x1;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public uint Flags, Type;
        public string TargetName;
        public string? Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist, AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias, UserName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CredRead(string target, uint type, uint flags, out IntPtr credential);
    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CredWrite(ref Credential credential, uint flags);
    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CredDelete(string target, uint type, uint flags);
    [DllImport("advapi32.dll")] private static extern void CredFree(IntPtr credential);
    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CryptProtectData(ref DataBlob dataIn, string? description,
        ref DataBlob entropy, IntPtr reserved, IntPtr prompt, int flags, out DataBlob dataOut);
    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CryptUnprotectData(ref DataBlob dataIn, IntPtr description,
        ref DataBlob entropy, IntPtr reserved, IntPtr prompt, int flags, out DataBlob dataOut);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr memory);

    /// <summary>DPAPI 加密 / 解密；解不开（换了电脑、换了用户、数据被改）返回 null。</summary>
    private static byte[]? Dpapi(byte[] input, byte[] entropy, bool protect)
    {
        var inputHandle = GCHandle.Alloc(input, GCHandleType.Pinned);
        var entropyHandle = GCHandle.Alloc(entropy, GCHandleType.Pinned);
        try
        {
            var dataIn = new DataBlob { Size = input.Length, Data = inputHandle.AddrOfPinnedObject() };
            var salt = new DataBlob { Size = entropy.Length, Data = entropyHandle.AddrOfPinnedObject() };
            DataBlob output;
            var ok = protect
                ? CryptProtectData(ref dataIn, Label, ref salt, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out output)
                : CryptUnprotectData(ref dataIn, IntPtr.Zero, ref salt, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out output);
            if (!ok) return null;
            try
            {
                var bytes = new byte[output.Size];
                Marshal.Copy(output.Data, bytes, 0, bytes.Length);
                return bytes;
            }
            finally
            {
                Marshal.Copy(new byte[output.Size], 0, output.Data, output.Size);
                LocalFree(output.Data);
            }
        }
        finally { inputHandle.Free(); entropyHandle.Free(); }
    }

    private static byte[]? WinRead(string target)
    {
        if (!CredRead(target, CredTypeGeneric, 0, out var pointer))
        {
            if (Marshal.GetLastWin32Error() == ErrorNotFound) return null;
            throw new IOException("无法读取 Windows 凭据管理器。");
        }
        try
        {
            var credential = Marshal.PtrToStructure<Credential>(pointer);
            var blob = new byte[credential.CredentialBlobSize];
            if (blob.Length > 0) Marshal.Copy(credential.CredentialBlob, blob, 0, blob.Length);
            return blob;
        }
        finally { CredFree(pointer); }
    }

    private static void WinWrite(string target, byte[] blob)
    {
        var memory = Marshal.AllocHGlobal(blob.Length);
        try
        {
            Marshal.Copy(blob, 0, memory, blob.Length);
            var credential = new Credential
            {
                Type = CredTypeGeneric, TargetName = target, UserName = Account, Comment = Label,
                CredentialBlobSize = (uint)blob.Length, CredentialBlob = memory, Persist = CredPersistLocalMachine
            };
            if (!CredWrite(ref credential, 0)) throw new IOException("无法保存 Windows 凭据。");
        }
        finally { Marshal.FreeHGlobal(memory); }
    }

    private static void WinDelete(string target)
    {
        if (!CredDelete(target, CredTypeGeneric, 0) && Marshal.GetLastWin32Error() != ErrorNotFound)
            throw new IOException("无法删除 Windows 凭据。");
    }

    // —— macOS：钥匙串 ——

    private const string Security = "/System/Library/Frameworks/Security.framework/Security";
    private const int ErrSecItemNotFound = -25300;

    [StructLayout(LayoutKind.Sequential)]
    private struct Timespec
    {
        public long Seconds, Nanoseconds;
    }

    [DllImport("/usr/lib/libSystem.B.dylib")] private static extern int gethostuuid(byte[] id, ref Timespec wait);
    [DllImport(Security)] private static extern int SecKeychainFindGenericPassword(IntPtr keychain, uint serviceLength, byte[] service,
        uint accountLength, byte[] account, out uint length, out IntPtr data, out IntPtr item);
    [DllImport(Security, EntryPoint = "SecKeychainFindGenericPassword")] private static extern int SecKeychainFindItem(IntPtr keychain,
        uint serviceLength, byte[] service, uint accountLength, byte[]? account, IntPtr length, IntPtr data, out IntPtr item);
    [DllImport(Security)] private static extern int SecKeychainAddGenericPassword(IntPtr keychain, uint serviceLength, byte[] service,
        uint accountLength, byte[] account, uint length, byte[] password, out IntPtr item);
    [DllImport(Security)] private static extern int SecKeychainItemModifyAttributesAndData(IntPtr item, IntPtr attributes, uint length, byte[] data);
    [DllImport(Security)] private static extern int SecKeychainItemDelete(IntPtr item);
    [DllImport(Security)] private static extern int SecKeychainItemFreeContent(IntPtr attributes, IntPtr data);
    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")] private static extern void CFRelease(IntPtr item);

    /// <summary>read 为真时读取；否则 password 为 null 删除、非 null 写入。</summary>
    private static string? Keychain(string serviceName, string accountName, string? password, bool read)
    {
        var service = Encoding.UTF8.GetBytes(serviceName);
        var account = Encoding.UTF8.GetBytes(accountName);
        var status = SecKeychainFindGenericPassword(IntPtr.Zero, (uint)service.Length, service, (uint)account.Length, account,
            out var length, out var data, out var item);
        try
        {
            if (read)
            {
                if (status == ErrSecItemNotFound) return null;
                if (status != 0) throw new IOException("无法读取系统钥匙串。");
                var bytes = new byte[length];
                Marshal.Copy(data, bytes, 0, bytes.Length);
                try { return Encoding.UTF8.GetString(bytes); }
                finally { CryptographicOperations.ZeroMemory(bytes); }
            }
            if (password is null)
            {
                if (status == 0 && SecKeychainItemDelete(item) != 0) throw new IOException("无法清除系统钥匙串。");
                if (status != 0 && status != ErrSecItemNotFound) throw new IOException("无法访问系统钥匙串。");
                return null;
            }
            var secret = Encoding.UTF8.GetBytes(password);
            try
            {
                if (status == 0) status = SecKeychainItemModifyAttributesAndData(item, IntPtr.Zero, (uint)secret.Length, secret);
                else if (status == ErrSecItemNotFound)
                {
                    status = SecKeychainAddGenericPassword(IntPtr.Zero, (uint)service.Length, service,
                        (uint)account.Length, account, (uint)secret.Length, secret, out var added);
                    if (added != IntPtr.Zero) CFRelease(added);
                }
                if (status != 0) throw new IOException("系统钥匙串拒绝保存密码。");
                return null;
            }
            finally { CryptographicOperations.ZeroMemory(secret); }
        }
        finally
        {
            if (data != IntPtr.Zero) SecKeychainItemFreeContent(IntPtr.Zero, data);
            if (item != IntPtr.Zero) CFRelease(item);
        }
    }

    /// <summary>删掉这个服务名下的所有条目（任意账号，包括别处拷来的）；只找条目、不读密码内容。</summary>
    private static void KeychainDeleteAll(string serviceName)
    {
        var service = Encoding.UTF8.GetBytes(serviceName);
        // 上限只为防止删除“成功”却仍查得到时死循环：最多删 MaxDeletes 条，再查一次仍有才报错，不能当作已清除
        const int MaxDeletes = 64;
        for (var deleted = 0; ; deleted++)
        {
            var status = SecKeychainFindItem(IntPtr.Zero, (uint)service.Length, service, 0, null, IntPtr.Zero, IntPtr.Zero, out var item);
            try
            {
                if (status == ErrSecItemNotFound) return;
                if (status != 0) throw new IOException("无法访问系统钥匙串。");
                if (deleted == MaxDeletes) throw new IOException("系统钥匙串中的同名条目未能全部清除。");
                if (SecKeychainItemDelete(item) != 0) throw new IOException("无法清除系统钥匙串。");
            }
            finally { if (item != IntPtr.Zero) CFRelease(item); }
        }
    }

    // —— Linux：Secret Service ——

    /// <summary>
    /// 密码只经 stdin 传给 secret-tool，不进命令行参数。lookup 返回密码；lookup / clear 找不到条目
    /// （退出码 1 且没有错误输出）算正常、返回 null，其他非零退出码才是凭据库出错。
    /// </summary>
    private static string? SecretTool(string[] args, string? input)
    {
        var start = new ProcessStartInfo("secret-tool")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        Process process;
        try { process = Process.Start(start) ?? throw new IOException("无法启动系统凭据库。"); }
        catch (System.ComponentModel.Win32Exception) { throw new IOException("未找到 secret-tool，无法使用系统凭据库。"); }
        using (process)
        {
            if (input is not null) process.StandardInput.Write(input);
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(10000)) { process.Kill(); throw new IOException("系统凭据库访问超时。"); }
            var notFound = process.ExitCode == 1 && args[0] is "lookup" or "clear"
                && string.IsNullOrWhiteSpace(error.GetAwaiter().GetResult());
            if (notFound) return null;
            if (process.ExitCode != 0) throw new IOException("系统凭据库不可用。");
            return args[0] == "lookup" ? output.GetAwaiter().GetResult().TrimEnd('\r', '\n') : null;
        }
    }

    // —— 旧版本条目 ——
    // 早期版本的条目没有绑定本机（直接存在 com.jianyuelab.can-pilot 下），不迁移，清掉后重新输入一次密码。
    private const string LegacyService = "com.jianyuelab.can-pilot", LegacyAccount = "network-password";
    private static bool _legacyCleared;

    private static void DeleteLegacy()
    {
        if (_legacyCleared) return;
        try
        {
            if (OperatingSystem.IsWindows()) WinDelete(LegacyService);
            else if (OperatingSystem.IsMacOS()) KeychainDeleteAll(LegacyService);
            else if (OperatingSystem.IsLinux()) SecretTool(["clear", "service", LegacyService, "account", LegacyAccount], null);
            _legacyCleared = true;
        }
        catch (IOException) { }
    }
}

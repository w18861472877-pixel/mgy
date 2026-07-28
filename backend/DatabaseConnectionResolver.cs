using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text;
using Npgsql;

public static class DatabaseConnectionResolver
{
    public static string Resolve(string? configuredConnection, IConfiguration configuration)
    {
        if (string.IsNullOrWhiteSpace(configuredConnection))
            throw new InvalidOperationException(
                "缺少 ConnectionStrings:Pg，系统拒绝使用内置高权限数据库默认值启动。");

        var builder = new NpgsqlConnectionStringBuilder(configuredConnection);
        if (!string.IsNullOrWhiteSpace(builder.Password))
            return builder.ConnectionString;

        if (!OperatingSystem.IsWindows())
            throw new InvalidOperationException(
                "数据库连接未提供密码；非 Windows 环境请通过 ConnectionStrings__Pg 注入完整连接。");

        var protectedFile = configuration["Database:ProtectedPasswordFile"]
            ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "FinanceApi",
                "database-password.dpapi");
        if (!File.Exists(protectedFile))
            throw new InvalidOperationException(
                $"缺少受保护的数据库密码文件：{protectedFile}。请先执行最小权限数据库角色迁移。");

        var cipher = File.ReadAllBytes(protectedFile);
        if (cipher.Length == 0)
            throw new InvalidOperationException("受保护的数据库密码文件为空，系统拒绝启动。");

        var plaintext = UnprotectForLocalMachine(cipher);
        try
        {
            builder.Password = Encoding.UTF8.GetString(plaintext);
            if (string.IsNullOrWhiteSpace(builder.Password))
                throw new InvalidOperationException("受保护的数据库密码为空，系统拒绝启动。");
            return builder.ConnectionString;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    static byte[] UnprotectForLocalMachine(byte[] cipher)
    {
        var inputHandle = GCHandle.Alloc(cipher, GCHandleType.Pinned);
        var output = new DataBlob();
        try
        {
            var input = new DataBlob
            {
                Length = cipher.Length,
                Data = inputHandle.AddrOfPinnedObject()
            };
            if (!CryptUnprotectData(
                    ref input,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    CryptProtectLocalMachine,
                    out output))
                throw new InvalidOperationException(
                    $"Windows 无法解密数据库密码，错误码：{Marshal.GetLastWin32Error()}。");

            var plaintext = new byte[output.Length];
            Marshal.Copy(output.Data, plaintext, 0, output.Length);
            return plaintext;
        }
        finally
        {
            inputHandle.Free();
            if (output.Data != IntPtr.Zero) LocalFree(output.Data);
        }
    }

    const int CryptProtectLocalMachine = 0x4;

    [StructLayout(LayoutKind.Sequential)]
    struct DataBlob
    {
        public int Length;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool CryptUnprotectData(
        ref DataBlob dataIn,
        IntPtr description,
        IntPtr optionalEntropy,
        IntPtr reserved,
        IntPtr prompt,
        int flags,
        out DataBlob dataOut);

    [DllImport("kernel32.dll")]
    static extern IntPtr LocalFree(IntPtr memory);
}

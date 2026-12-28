using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace pc_control_client.Native
{
    /// <summary>
    /// 외부 패키지 없이 Windows DPAPI(crypt32.dll)로 민감한 문자열(TOTP 시크릿 등)을
    /// 현재 사용자(CurrentUser) 범위로 암호화/복호화하는 헬퍼입니다.
    /// </summary>
    public static class DpapiHelper
    {
        public const string ProtectedPrefix = "dpapi:";
        public const string LocalMachineProtectedPrefix = "dpapi-lm:";
        private const int CryptProtectUiForbidden = 0x1;
        private const int CryptProtectLocalMachine = 0x4;

        [StructLayout(LayoutKind.Sequential)]
        private struct DataBlob
        {
            public int cbData;
            public IntPtr pbData;
        }

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptProtectData(
            ref DataBlob pDataIn,
            string? szDataDescr,
            IntPtr pOptionalEntropy,
            IntPtr pvReserved,
            IntPtr pPromptStruct,
            int dwFlags,
            out DataBlob pDataOut);

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptUnprotectData(
            ref DataBlob pDataIn,
            IntPtr ppszDataDescr,
            IntPtr pOptionalEntropy,
            IntPtr pvReserved,
            IntPtr pPromptStruct,
            int dwFlags,
            out DataBlob pDataOut);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr hMem);

        public static bool IsProtected(string? value)
        {
            return !string.IsNullOrEmpty(value) &&
                   (value.StartsWith(ProtectedPrefix, StringComparison.Ordinal) ||
                    value.StartsWith(LocalMachineProtectedPrefix, StringComparison.Ordinal));
        }

        /// <summary>
        /// 평문 바이트 배열을 Windows DPAPI로 암호화합니다.
        /// useLocalMachine=true이면 LocalMachine 범위로 암호화합니다.
        /// </summary>
        public static byte[] ProtectBytes(byte[] plainBytes, bool useLocalMachine = false)
        {
            if (plainBytes == null)
            {
                throw new ArgumentNullException(nameof(plainBytes));
            }

            if (plainBytes.Length == 0)
            {
                return Array.Empty<byte>();
            }

            DataBlob inBlob = default;
            DataBlob outBlob = default;
            int flags = CryptProtectUiForbidden | (useLocalMachine ? CryptProtectLocalMachine : 0);

            try
            {
                inBlob.cbData = plainBytes.Length;
                inBlob.pbData = Marshal.AllocHGlobal(plainBytes.Length);
                Marshal.Copy(plainBytes, 0, inBlob.pbData, plainBytes.Length);

                if (!CryptProtectData(ref inBlob, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, flags, out outBlob))
                {
                    int err = Marshal.GetLastWin32Error();
                    throw new InvalidOperationException($"DPAPI 암호화 실패 (Win32 error: {err})");
                }

                byte[] outputBytes = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, outputBytes, 0, outBlob.cbData);
                return outputBytes;
            }
            finally
            {
                if (inBlob.pbData != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(inBlob.pbData);
                }
                if (outBlob.pbData != IntPtr.Zero)
                {
                    LocalFree(outBlob.pbData);
                }
            }
        }

        /// <summary>
        /// Windows DPAPI로 암호화된 바이트 배열을 복호화합니다. 실패 시 null을 반환합니다.
        /// </summary>
        public static byte[]? UnprotectBytes(byte[] cipherBytes)
        {
            if (cipherBytes == null || cipherBytes.Length == 0)
            {
                return Array.Empty<byte>();
            }

            DataBlob inBlob = default;
            DataBlob outBlob = default;

            try
            {
                inBlob.cbData = cipherBytes.Length;
                inBlob.pbData = Marshal.AllocHGlobal(cipherBytes.Length);
                Marshal.Copy(cipherBytes, 0, inBlob.pbData, cipherBytes.Length);

                if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outBlob))
                {
                    return null;
                }

                byte[] plainBytes = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, plainBytes, 0, outBlob.cbData);
                return plainBytes;
            }
            finally
            {
                if (inBlob.pbData != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(inBlob.pbData);
                }
                if (outBlob.pbData != IntPtr.Zero)
                {
                    LocalFree(outBlob.pbData);
                }
            }
        }

        /// <summary>
        /// 평문 문자열을 DPAPI로 암호화하여 "dpapi:&lt;base64&gt;" 또는 "dpapi-lm:&lt;base64&gt;" 형태로 반환합니다.
        /// 이미 보호된 문자열이면 그대로 반환합니다.
        /// </summary>
        public static string? ProtectToString(string? plaintext, bool useLocalMachine = false)
        {
            if (string.IsNullOrEmpty(plaintext))
            {
                return plaintext;
            }

            if (IsProtected(plaintext))
            {
                return plaintext;
            }

            byte[] inputBytes = Encoding.UTF8.GetBytes(plaintext);
            try
            {
                byte[] outputBytes = ProtectBytes(inputBytes, useLocalMachine);
                string prefix = useLocalMachine ? LocalMachineProtectedPrefix : ProtectedPrefix;
                return prefix + Convert.ToBase64String(outputBytes);
            }
            finally
            {
                Array.Clear(inputBytes, 0, inputBytes.Length);
            }
        }

        /// <summary>
        /// "dpapi:&lt;base64&gt;" 또는 "dpapi-lm:&lt;base64&gt;" 문자열을 복호화합니다.
        /// 접두사가 없는 기존 평문 값은 하위 호환을 위해 그대로 반환합니다.
        /// 복호화에 실패하면 null을 반환하며 비밀값은 로그에 남기지 않습니다.
        /// </summary>
        public static string? UnprotectFromString(string? stored)
        {
            if (string.IsNullOrEmpty(stored))
            {
                return stored;
            }

            if (!IsProtected(stored))
            {
                return stored;
            }

            string prefix = stored.StartsWith(LocalMachineProtectedPrefix, StringComparison.Ordinal)
                ? LocalMachineProtectedPrefix
                : ProtectedPrefix;
            string base64 = stored.Substring(prefix.Length);
            byte[] cipherBytes;
            try
            {
                cipherBytes = Convert.FromBase64String(base64);
            }
            catch (FormatException)
            {
                return null;
            }

            byte[]? plainBytes = UnprotectBytes(cipherBytes);
            if (plainBytes == null)
            {
                return null;
            }

            try
            {
                return Encoding.UTF8.GetString(plainBytes);
            }
            finally
            {
                Array.Clear(plainBytes, 0, plainBytes.Length);
            }
        }

        /// <summary>
        /// 민감한 디렉터리의 접근 권한을 SYSTEM과 Administrators 전용으로 제한합니다.
        /// 일반 사용자 계정은 조회/읽기/쓰기/삭제할 수 없습니다.
        /// </summary>
        public static bool RestrictDirectoryToAdminsOnly(string dirPath)
        {
            try
            {
                if (!Directory.Exists(dirPath)) return false;

                var dirInfo = new DirectoryInfo(dirPath);
                var security = new DirectorySecurity();
                security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

                security.AddAccessRule(new FileSystemAccessRule(
                    new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                    FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None,
                    AccessControlType.Allow));

                security.AddAccessRule(new FileSystemAccessRule(
                    new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                    FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None,
                    AccessControlType.Allow));

                dirInfo.SetAccessControl(security);
                return true;
            }
            catch (Exception ex)
            {
                SimpleLogger.Log($"[Security] 디렉터리 관리자 전용 ACL 적용 실패: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// 민감한 파일의 접근 권한을 SYSTEM과 Administrators 전용으로 제한합니다.
        /// 일반 사용자 계정은 읽기/쓰기/삭제할 수 없습니다.
        /// </summary>
        public static bool RestrictFileToAdminsOnly(string filePath)
        {
            try
            {
                if (!File.Exists(filePath)) return false;

                var fileInfo = new FileInfo(filePath);
                var security = new FileSecurity();
                security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

                security.AddAccessRule(new FileSystemAccessRule(
                    new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                    FileSystemRights.FullControl,
                    AccessControlType.Allow));

                security.AddAccessRule(new FileSystemAccessRule(
                    new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                    FileSystemRights.FullControl,
                    AccessControlType.Allow));

                fileInfo.SetAccessControl(security);
                return true;
            }
            catch (Exception ex)
            {
                SimpleLogger.Log($"[Security] 파일 관리자 전용 ACL 적용 실패: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// 민감한 설정 파일의 접근 권한을 현재 사용자, SYSTEM, Administrators로 제한합니다.
        /// </summary>
        public static void RestrictFileToCurrentUser(string filePath)
        {
            try
            {
                if (!File.Exists(filePath)) return;

                var fileInfo = new FileInfo(filePath);
                var security = new FileSecurity();
                security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

                SecurityIdentifier? currentUser = WindowsIdentity.GetCurrent().User;
                if (currentUser != null)
                {
                    security.AddAccessRule(new FileSystemAccessRule(
                        currentUser,
                        FileSystemRights.FullControl,
                        AccessControlType.Allow));
                }

                security.AddAccessRule(new FileSystemAccessRule(
                    new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                    FileSystemRights.FullControl,
                    AccessControlType.Allow));

                security.AddAccessRule(new FileSystemAccessRule(
                    new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                    FileSystemRights.FullControl,
                    AccessControlType.Allow));

                fileInfo.SetAccessControl(security);
            }
            catch (Exception ex)
            {
                SimpleLogger.Log($"[Security] 설정 파일 ACL 제한 적용 실패: {ex.Message}");
            }
        }
    }
}

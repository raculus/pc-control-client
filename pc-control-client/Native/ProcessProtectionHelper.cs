using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;

namespace pc_control_client.Native
{
    /// <summary>
    /// 현재 프로세스의 DACL에 종료/일시중지/메모리 조작 거부(Deny) ACE를 추가하여
    /// 일반 사용자 권한의 작업 관리자에서 종료되지 않도록 보호합니다.
    /// 주의: 관리자 권한/SYSTEM 권한의 강제 종료는 OS 보안 모델상 원천 차단할 수 없으므로
    /// Watchdog 상호 감시 및 작업 스케줄러 자동 복구와 함께 사용해야 합니다.
    /// </summary>
    public static class ProcessProtectionHelper
    {
        private const int SE_KERNEL_OBJECT = 6;
        private const uint DACL_SECURITY_INFORMATION = 0x00000004;

        // 차단할 프로세스 접근 권한 마스크
        private const int PROCESS_TERMINATE = 0x0001;
        private const int PROCESS_CREATE_THREAD = 0x0002;
        private const int PROCESS_VM_OPERATION = 0x0008;
        private const int PROCESS_VM_WRITE = 0x0020;
        private const int PROCESS_SUSPEND_RESUME = 0x0800;

        private const int DeniedAccessMask =
            PROCESS_TERMINATE |
            PROCESS_CREATE_THREAD |
            PROCESS_VM_OPERATION |
            PROCESS_VM_WRITE |
            PROCESS_SUSPEND_RESUME;

        private const int ERROR_SUCCESS = 0;
        private const int ERROR_INSUFFICIENT_BUFFER = 122;

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool GetKernelObjectSecurity(
            IntPtr handle,
            uint securityInformation,
            byte[]? pSecurityDescriptor,
            uint nLength,
            out uint lpnLengthNeeded);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern uint SetSecurityInfo(
            IntPtr handle,
            int objectType,
            uint securityInfo,
            IntPtr psidOwner,
            IntPtr psidGroup,
            byte[]? pDacl,
            IntPtr pSacl);

        /// <summary>
        /// 현재 프로세스에 종료 방지 DACL을 적용합니다.
        /// </summary>
        public static bool ApplySelfTerminationProtection(out string? errorMessage)
        {
            errorMessage = null;
            try
            {
                IntPtr hProcess = GetCurrentProcess();

                // 1. 기존 보안 설명자 크기 조회
                GetKernelObjectSecurity(hProcess, DACL_SECURITY_INFORMATION, null, 0, out uint needed);
                int lastError = Marshal.GetLastWin32Error();
                if (needed == 0 || (lastError != ERROR_INSUFFICIENT_BUFFER && lastError != ERROR_SUCCESS))
                {
                    errorMessage = $"GetKernelObjectSecurity 크기 조회 실패: {new Win32Exception(lastError).Message}";
                    return false;
                }

                byte[] sdBuffer = new byte[needed];
                if (!GetKernelObjectSecurity(hProcess, DACL_SECURITY_INFORMATION, sdBuffer, needed, out _))
                {
                    errorMessage = $"GetKernelObjectSecurity 실패: {new Win32Exception(Marshal.GetLastWin32Error()).Message}";
                    return false;
                }

                // 2. 관리되는 CommonSecurityDescriptor로 파싱
                var rawSd = new RawSecurityDescriptor(sdBuffer, 0);
                var csd = new CommonSecurityDescriptor(false, false, rawSd);
                var everyoneSid = new SecurityIdentifier(WellKnownSidType.WorldSid, null);

                // 이미 동일한 Deny ACE가 있으면 중복 추가 생략
                if (csd.DiscretionaryAcl != null)
                {
                    bool alreadyProtected = false;
                    foreach (GenericAce ace in csd.DiscretionaryAcl)
                    {
                        if (ace is CommonAce commonAce &&
                            commonAce.AceQualifier == AceQualifier.AccessDenied &&
                            commonAce.SecurityIdentifier.Equals(everyoneSid) &&
                            (commonAce.AccessMask & DeniedAccessMask) == DeniedAccessMask)
                        {
                            alreadyProtected = true;
                            break;
                        }
                    }

                    if (alreadyProtected)
                    {
                        return true;
                    }
                }

                // 3. Everyone에 대한 Terminate/Suspend/VM_Write 거부 ACE 추가
                //    (CommonSecurityDescriptor는 Deny ACE를 Allow ACE 앞에 정규 순서로 배치함)
                csd.DiscretionaryAcl ??= new DiscretionaryAcl(false, false, 4);
                csd.DiscretionaryAcl.AddAccess(
                    AccessControlType.Deny,
                    everyoneSid,
                    DeniedAccessMask,
                    InheritanceFlags.None,
                    PropagationFlags.None);

                // 4. 수정된 DACL을 커널 객체에 반영
                byte[] newSdBytes = new byte[csd.BinaryLength];
                csd.GetBinaryForm(newSdBytes, 0);
                var newRawSd = new RawSecurityDescriptor(newSdBytes, 0);
                if (newRawSd.DiscretionaryAcl == null)
                {
                    errorMessage = "생성된 DACL이 null입니다.";
                    return false;
                }

                byte[] daclBytes = new byte[newRawSd.DiscretionaryAcl.BinaryLength];
                newRawSd.DiscretionaryAcl.GetBinaryForm(daclBytes, 0);

                uint result = SetSecurityInfo(
                    hProcess,
                    SE_KERNEL_OBJECT,
                    DACL_SECURITY_INFORMATION,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    daclBytes,
                    IntPtr.Zero);

                if (result != ERROR_SUCCESS)
                {
                    errorMessage = $"SetSecurityInfo 실패: {new Win32Exception((int)result).Message}";
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                errorMessage = ex.Message;
                return false;
            }
        }
    }
}

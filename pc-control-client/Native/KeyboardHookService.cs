using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace pc_control_client.Native
{
    /// <summary>
    /// Low-Level Keyboard Hook (WH_KEYBOARD_LL) 서비스.
    /// 1) 일시정지 잠금 중 우회 단축키(Alt+Tab, Win, Alt+F4, Ctrl+Esc)를 차단합니다.
    /// 2) 관리자 유지보수용 숨김 단축키(Ctrl+Alt+Shift+Q)를 감지합니다.
    /// </summary>
    public sealed class KeyboardHookService : IDisposable
    {
        private IntPtr _hookId = IntPtr.Zero;
        private readonly Win32Interop.LowLevelKeyboardProc _proc;

        public bool BlockSystemShortcuts { get; set; }
        public event Action? MaintenanceShortcutPressed;

        public KeyboardHookService()
        {
            _proc = HookCallback;
        }

        public void Start()
        {
            if (_hookId != IntPtr.Zero) return;

            try
            {
                using var curProcess = Process.GetCurrentProcess();
                using var curModule = curProcess.MainModule;
                IntPtr moduleHandle = Win32Interop.GetModuleHandle(curModule?.ModuleName);
                _hookId = Win32Interop.SetWindowsHookEx(Win32Interop.WH_KEYBOARD_LL, _proc, moduleHandle, 0);

                if (_hookId == IntPtr.Zero)
                {
                    SimpleLogger.Log($"[KeyboardHook] 훅 등록 실패 (Win32 Error: {Marshal.GetLastWin32Error()})");
                }
                else
                {
                    SimpleLogger.Log("[KeyboardHook] WH_KEYBOARD_LL 등록 성공");
                }
            }
            catch (Exception ex)
            {
                SimpleLogger.LogError("[KeyboardHook] 훅 시작 예외", ex);
            }
        }

        public void Stop()
        {
            if (_hookId != IntPtr.Zero)
            {
                Win32Interop.UnhookWindowsHookEx(_hookId);
                _hookId = IntPtr.Zero;
            }
        }

        private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                int msg = wParam.ToInt32();
                bool isKeyDown = msg == Win32Interop.WM_KEYDOWN || msg == Win32Interop.WM_SYSKEYDOWN;

                if (isKeyDown)
                {
                    var kb = Marshal.PtrToStructure<Win32Interop.KBDLLHOOKSTRUCT>(lParam);
                    uint vk = kb.vkCode;

                    bool ctrlDown = IsKeyDown(Win32Interop.VK_LCONTROL) || IsKeyDown(Win32Interop.VK_RCONTROL) || IsKeyDown(Win32Interop.VK_CONTROL);
                    bool shiftDown = IsKeyDown(Win32Interop.VK_LSHIFT) || IsKeyDown(Win32Interop.VK_RSHIFT) || IsKeyDown(Win32Interop.VK_SHIFT);
                    bool altDown = (kb.flags & Win32Interop.LLKHF_ALTDOWN) != 0 || IsKeyDown(Win32Interop.VK_LMENU) || IsKeyDown(Win32Interop.VK_RMENU);

                    // 숨김 유지보수 단축키: Ctrl + Alt + Shift + Q
                    if (ctrlDown && altDown && shiftDown && vk == Win32Interop.VK_Q)
                    {
                        SimpleLogger.Log("[KeyboardHook] 유지보수 단축키 감지 (Ctrl+Alt+Shift+Q)");
                        MaintenanceShortcutPressed?.Invoke();
                        return (IntPtr)1;
                    }

                    if (BlockSystemShortcuts)
                    {
                        // Win 키 단독/조합 차단
                        if (vk == Win32Interop.VK_LWIN || vk == Win32Interop.VK_RWIN)
                            return (IntPtr)1;

                        // Alt+Tab 차단
                        if (altDown && vk == Win32Interop.VK_TAB)
                            return (IntPtr)1;

                        // Alt+F4 차단
                        if (altDown && vk == Win32Interop.VK_F4)
                            return (IntPtr)1;

                        // Alt+Esc 차단
                        if (altDown && vk == Win32Interop.VK_ESCAPE)
                            return (IntPtr)1;

                        // Ctrl+Esc (시작 메뉴) 차단
                        if (ctrlDown && vk == Win32Interop.VK_ESCAPE)
                            return (IntPtr)1;
                    }
                }
            }

            return Win32Interop.CallNextHookEx(_hookId, nCode, wParam, lParam);
        }

        private static bool IsKeyDown(int vKey)
        {
            return (Win32Interop.GetAsyncKeyState(vKey) & 0x8000) != 0;
        }

        public void Dispose()
        {
            Stop();
        }
    }
}

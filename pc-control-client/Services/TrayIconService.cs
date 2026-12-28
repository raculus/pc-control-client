using pc_control_client.Native;
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace pc_control_client.Services
{
    /// <summary>
    /// 순수 Win32 Shell_NotifyIcon 기반 시스템 트레이 아이콘 서비스.
    /// 추가 NuGet 패키지 없이 백그라운드 상주, 창 복원, 유지보수 종료 메뉴를 제공합니다.
    /// </summary>
    public sealed class TrayIconService : IDisposable
    {
        private const uint CmdShowWindow = 1001;
        private const uint CmdMaintenanceExit = 1002;
        private const string WindowClassName = "PCControlClientTrayWindowClass";

        private Thread? _trayThread;
        private IntPtr _hwnd = IntPtr.Zero;
        private IntPtr _hIcon = IntPtr.Zero;
        private Win32Interop.NOTIFYICONDATA _nid;
        private Win32Interop.WndProcDelegate? _wndProcDelegate;
        private bool _disposed;

        public bool ProtectionEnabled { get; set; }
        public event Action? ShowWindowRequested;
        public event Action? MaintenanceExitRequested;

        public void Start(string tooltip = "PC 사용시간 관리")
        {
            if (_trayThread != null) return;

            _trayThread = new Thread(() => RunMessageLoop(tooltip))
            {
                IsBackground = true,
                Name = "TrayIconThread"
            };
            _trayThread.SetApartmentState(ApartmentState.STA);
            _trayThread.Start();
        }

        private void RunMessageLoop(string tooltip)
        {
            try
            {
                _wndProcDelegate = WndProc;
                IntPtr hInstance = Win32Interop.GetModuleHandle(null);

                var wndClass = new Win32Interop.WNDCLASSEX
                {
                    cbSize = (uint)Marshal.SizeOf<Win32Interop.WNDCLASSEX>(),
                    lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate),
                    hInstance = hInstance,
                    lpszClassName = WindowClassName
                };
                Win32Interop.RegisterClassEx(ref wndClass);

                _hwnd = Win32Interop.CreateWindowEx(
                    0,
                    WindowClassName,
                    "PCControlClientTrayHost",
                    0,
                    0, 0, 0, 0,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    hInstance,
                    IntPtr.Zero
                );

                string iconPath = Path.Combine(AppContext.BaseDirectory, "icon.ico");
                if (File.Exists(iconPath))
                {
                    _hIcon = Win32Interop.LoadImage(
                        IntPtr.Zero,
                        iconPath,
                        Win32Interop.IMAGE_ICON,
                        16,
                        16,
                        Win32Interop.LR_LOADFROMFILE | Win32Interop.LR_DEFAULTSIZE
                    );
                }

                if (_hIcon == IntPtr.Zero)
                {
                    _hIcon = Win32Interop.LoadIcon(IntPtr.Zero, Win32Interop.IDI_APPLICATION);
                }

                _nid = new Win32Interop.NOTIFYICONDATA
                {
                    cbSize = Marshal.SizeOf<Win32Interop.NOTIFYICONDATA>(),
                    hWnd = _hwnd,
                    uID = 1,
                    uFlags = Win32Interop.NIF_MESSAGE | Win32Interop.NIF_ICON | Win32Interop.NIF_TIP,
                    uCallbackMessage = Win32Interop.WM_TRAYICON,
                    hIcon = _hIcon,
                    szTip = tooltip,
                    szInfo = string.Empty,
                    szInfoTitle = string.Empty
                };

                Win32Interop.Shell_NotifyIcon(Win32Interop.NIM_ADD, ref _nid);

                while (Win32Interop.GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
                {
                    Win32Interop.TranslateMessage(ref msg);
                    Win32Interop.DispatchMessage(ref msg);
                }
            }
            catch (Exception ex)
            {
                SimpleLogger.LogError("[TrayIcon] 트레이 스레드 오류", ex);
            }
        }

        private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            if (msg == Win32Interop.WM_TRAYICON)
            {
                int mouseMsg = lParam.ToInt32();
                if (mouseMsg == Win32Interop.WM_LBUTTONDBLCLK)
                {
                    ShowWindowRequested?.Invoke();
                }
                else if (mouseMsg == Win32Interop.WM_RBUTTONUP)
                {
                    ShowContextMenu(hWnd);
                }
                return IntPtr.Zero;
            }

            if (msg == Win32Interop.WM_DESTROY)
            {
                Win32Interop.PostQuitMessage(0);
                return IntPtr.Zero;
            }

            return Win32Interop.DefWindowProc(hWnd, msg, wParam, lParam);
        }

        private void ShowContextMenu(IntPtr hWnd)
        {
            IntPtr hMenu = Win32Interop.CreatePopupMenu();
            if (hMenu == IntPtr.Zero) return;

            try
            {
                Win32Interop.AppendMenu(hMenu, Win32Interop.MF_STRING, (UIntPtr)CmdShowWindow, "창 열기");
                Win32Interop.AppendMenu(hMenu, Win32Interop.MF_SEPARATOR, UIntPtr.Zero, string.Empty);
                Win32Interop.AppendMenu(
                    hMenu,
                    Win32Interop.MF_STRING,
                    (UIntPtr)CmdMaintenanceExit,
                    ProtectionEnabled ? "관리자 종료..." : "종료");

                Win32Interop.GetCursorPos(out var pt);
                Win32Interop.SetForegroundWindow(hWnd);

                int cmd = Win32Interop.TrackPopupMenu(
                    hMenu,
                    Win32Interop.TPM_RIGHTBUTTON | Win32Interop.TPM_RETURNCMD,
                    pt.X,
                    pt.Y,
                    0,
                    hWnd,
                    IntPtr.Zero
                );

                if (cmd == CmdShowWindow)
                {
                    ShowWindowRequested?.Invoke();
                }
                else if (cmd == CmdMaintenanceExit)
                {
                    MaintenanceExitRequested?.Invoke();
                }
            }
            finally
            {
                Win32Interop.DestroyMenu(hMenu);
            }
        }

        public void UpdateTooltip(string tooltip)
        {
            if (_disposed || _hwnd == IntPtr.Zero) return;

            try
            {
                string safeTip = string.IsNullOrEmpty(tooltip) ? "PC 사용시간 관리" : tooltip;
                if (safeTip.Length > 127)
                {
                    safeTip = safeTip[..127];
                }

                _nid.uFlags = Win32Interop.NIF_TIP;
                _nid.szTip = safeTip;
                Win32Interop.Shell_NotifyIcon(Win32Interop.NIM_MODIFY, ref _nid);
            }
            catch (Exception ex)
            {
                SimpleLogger.LogError("[TrayIcon] 툴팁 업데이트 실패", ex);
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            try
            {
                if (_hwnd != IntPtr.Zero)
                {
                    Win32Interop.Shell_NotifyIcon(Win32Interop.NIM_DELETE, ref _nid);
                    Win32Interop.PostMessage(_hwnd, Win32Interop.WM_DESTROY, IntPtr.Zero, IntPtr.Zero);
                }
            }
            catch
            {
                // 무시
            }
        }
    }
}

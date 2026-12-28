using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using NativeWin32 = pc_control_client.Native.Win32Interop;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using WinRT.Interop;

namespace pc_control_client
{
    public sealed partial class PauseLockWindow : Window
    {
        private readonly IntPtr _hWnd;
        private readonly AppWindow _appWindow;
        private readonly NativeWin32.RECT _bounds;
        private readonly DispatcherTimer _focusGuardTimer = new();
        private bool _allowClose;

        public event Action? ResumeRequested;

        public PauseLockWindow(NativeWin32.RECT monitorBounds, bool isPrimary)
        {
            InitializeComponent();

            _bounds = monitorBounds;
            _hWnd = WindowNative.GetWindowHandle(this);
            var windowId = Win32Interop.GetWindowIdFromWindow(_hWnd);
            _appWindow = AppWindow.GetFromWindowId(windowId);

            if (!isPrimary)
            {
                TxtLockSubtitle.Text = "주 모니터에서 [사용 재개하기] 버튼을 눌러 주세요.";
                BtnResume.Visibility = Visibility.Collapsed;
            }

            ConfigureBorderlessTopMost();

            Closed += OnWindowClosed;
            Activated += OnWindowActivated;

            _focusGuardTimer.Interval = TimeSpan.FromMilliseconds(350);
            _focusGuardTimer.Tick += (s, e) => EnsureTopMostAndFocused();
        }

        private void ConfigureBorderlessTopMost()
        {
            if (_appWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.IsMaximizable = false;
                presenter.IsMinimizable = false;
                presenter.IsResizable = false;
                presenter.SetBorderAndTitleBar(false, false);
                presenter.IsAlwaysOnTop = true;
            }

            // 작업 표시줄/Alt+Tab 목록에서 숨김
            int exStyle = NativeWin32.GetWindowLong(_hWnd, NativeWin32.GWL_EXSTYLE);
            NativeWin32.SetWindowLong(_hWnd, NativeWin32.GWL_EXSTYLE, exStyle | NativeWin32.WS_EX_TOOLWINDOW);

            int width = Math.Max(_bounds.Right - _bounds.Left, 100);
            int height = Math.Max(_bounds.Bottom - _bounds.Top, 100);

            NativeWin32.SetWindowPos(
                _hWnd,
                NativeWin32.HWND_TOPMOST,
                _bounds.Left,
                _bounds.Top,
                width,
                height,
                NativeWin32.SWP_SHOWWINDOW
            );
        }

        public void UpdateTimeSummary(RemainingTimeState state)
        {
            string effectiveText = RemainingTimeState.FormatHoursMinutes(state.DisplayEffectiveSeconds);
            string nominalText = RemainingTimeState.FormatHoursMinutes(state.DisplayNominalSeconds);
            string badge = state.FormatMultiplierBadge();

            if (state.IsPaused)
            {
                TxtPauseElapsed.Visibility = Visibility.Visible;
                TxtPauseElapsed.Text = $"일시정지 경과 시간 {RemainingTimeState.FormatMinutesSeconds(state.DisplayPauseElapsedSeconds)}";
            }
            else
            {
                TxtPauseElapsed.Visibility = Visibility.Collapsed;
            }

            TxtEffectiveTime.Text = $"실질 남은 시간 {effectiveText}";
            TxtNominalTime.Text = $"남은 시간 {nominalText} · {badge}";
        }

        public void ShowAndLock()
        {
            Activate();
            EnsureTopMostAndFocused();
            _focusGuardTimer.Start();
        }

        public void ForceClose()
        {
            _allowClose = true;
            _focusGuardTimer.Stop();
            Close();
        }

        private void EnsureTopMostAndFocused()
        {
            if (_allowClose) return;

            int width = Math.Max(_bounds.Right - _bounds.Left, 100);
            int height = Math.Max(_bounds.Bottom - _bounds.Top, 100);

            NativeWin32.SetWindowPos(
                _hWnd,
                NativeWin32.HWND_TOPMOST,
                _bounds.Left,
                _bounds.Top,
                width,
                height,
                NativeWin32.SWP_SHOWWINDOW
            );

            if (BtnResume.Visibility == Visibility.Visible)
            {
                IntPtr fg = NativeWin32.GetForegroundWindow();
                if (fg != _hWnd)
                {
                    NativeWin32.BringWindowToTop(_hWnd);
                    NativeWin32.SetForegroundWindow(_hWnd);
                }
            }
        }

        private void OnWindowActivated(object sender, WindowActivatedEventArgs args)
        {
            if (!_allowClose && args.WindowActivationState == WindowActivationState.Deactivated && BtnResume.Visibility == Visibility.Visible)
            {
                EnsureTopMostAndFocused();
            }
        }

        private void OnWindowClosed(object sender, WindowEventArgs args)
        {
            if (!_allowClose)
            {
                args.Handled = true;
            }
        }

        private void BtnResume_Click(object sender, RoutedEventArgs e)
        {
            ResumeRequested?.Invoke();
        }

        /// <summary>
        /// 현재 연결된 모든 모니터의 물리 좌표 영역을 반환합니다.
        /// </summary>
        public static List<(NativeWin32.RECT Bounds, bool IsPrimary)> GetAllMonitors()
        {
            var monitors = new List<(NativeWin32.RECT Bounds, bool IsPrimary)>();

            NativeWin32.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero,
                (IntPtr hMonitor, IntPtr hdcMonitor, ref NativeWin32.RECT lprcMonitor, IntPtr dwData) =>
                {
                    var info = new NativeWin32.MONITORINFO
                    {
                        cbSize = Marshal.SizeOf<NativeWin32.MONITORINFO>()
                    };
                    if (NativeWin32.GetMonitorInfo(hMonitor, ref info))
                    {
                        bool isPrimary = (info.dwFlags & 1) != 0; // MONITORINFOF_PRIMARY = 1
                        monitors.Add((info.rcMonitor, isPrimary));
                    }
                    return true;
                }, IntPtr.Zero);

            if (monitors.Count == 0)
            {
                monitors.Add((new NativeWin32.RECT
                {
                    Left = NativeWin32.GetSystemMetrics(NativeWin32.SM_XVIRTUALSCREEN),
                    Top = NativeWin32.GetSystemMetrics(NativeWin32.SM_YVIRTUALSCREEN),
                    Right = NativeWin32.GetSystemMetrics(NativeWin32.SM_XVIRTUALSCREEN) + NativeWin32.GetSystemMetrics(NativeWin32.SM_CXVIRTUALSCREEN),
                    Bottom = NativeWin32.GetSystemMetrics(NativeWin32.SM_YVIRTUALSCREEN) + NativeWin32.GetSystemMetrics(NativeWin32.SM_CYVIRTUALSCREEN)
                }, true));
            }

            return monitors;
        }
    }
}

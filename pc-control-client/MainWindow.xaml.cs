using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using pc_control_client.Config;
using NativeWin32 = pc_control_client.Native.Win32Interop;
using pc_control_client.Services;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using Windows.System;
using WinRT.Interop;

namespace pc_control_client
{
    public sealed class ChatDisplayItem
    {
        public string MessageId { get; set; } = string.Empty;
        public string Header { get; set; } = string.Empty;
        public string Content { get; set; } = string.Empty;
        public HorizontalAlignment BubbleAlignment { get; set; } = HorizontalAlignment.Left;
        public Brush BubbleBackground { get; set; } = new SolidColorBrush(Colors.DimGray);
    }

    public sealed partial class MainWindow : Window
    {
        private readonly IntPtr _hWnd;
        private readonly AppWindow _appWindow;
        private readonly ClientSettings _settings;
        private readonly StatusMonitorService _monitorService;
        private readonly pc_control_client.Native.KeyboardHookService _keyboardHook;
        private readonly TamperProtectionService _tamperProtection;
        private readonly TrayIconService _trayIcon;

        private readonly List<PauseLockWindow> _lockWindows = new();
        private readonly ObservableCollection<ChatDisplayItem> _chatItems = new();

        private const int WindowWidth = 320;
        private const int CollapsedWindowHeight = 468;
        private const int ExpandedWindowHeight = 708;

        private bool _isChatExpanded;
        private int _unreadMessageCount;
        private bool _allowRealExit;
        private bool _maintenanceDialogOpen;
        private bool _protectionActivated;
        private bool _isServerGaming;
        private bool _isLocalGameRunning;
        private bool _pauseRequestInFlight;
        private bool IsGameActive => _isServerGaming || _isLocalGameRunning;
        private double _lastScale = 1.0;

        public MainWindow()
        {
            InitializeComponent();

            _hWnd = WindowNative.GetWindowHandle(this);
            WindowId windowId = Win32Interop.GetWindowIdFromWindow(_hWnd);
            _appWindow = AppWindow.GetFromWindowId(windowId);

            SetWindowPositionAndSize(WindowWidth, CollapsedWindowHeight);
            RootGrid.Loaded += RootGrid_Loaded;

            _settings = ClientSettingsStore.Load();
            ChatListView.ItemsSource = _chatItems;

            // 서비스 초기화
            _monitorService = new StatusMonitorService(_settings);
            _monitorService.StatusUpdated += OnStatusUpdated;
            _monitorService.TimeStateUpdated += OnTimeStateUpdated;
            _monitorService.ServerUrlChanged += OnServerUrlChanged;
            _monitorService.ServerUrlLockChanged += OnServerUrlLockChanged;
            _monitorService.InitialServerConfiguredChanged += OnInitialServerConfiguredChanged;
            _monitorService.PauseStateChanged += OnPauseStateChanged;
            _monitorService.PauseQuotaChanged += OnPauseQuotaChanged;
            _monitorService.ChatMessageReceived += OnChatMessageReceived;
            _monitorService.ChatMessageSendFailed += OnChatMessageSendFailed;
            _monitorService.TelemetryUpdated += OnTelemetryUpdated;
            _monitorService.MaintenanceExitAuthorized += OnMaintenanceExitAuthorized;
            _monitorService.PairingSucceeded += OnPairingSucceeded;
            _monitorService.PairingReset += OnPairingReset;
            _monitorService.ConnectionHealthChanged += OnConnectionHealthChanged;

            _keyboardHook = new pc_control_client.Native.KeyboardHookService();
            _keyboardHook.MaintenanceShortcutPressed += OnMaintenanceShortcutPressed;

            _tamperProtection = new TamperProtectionService();

            _trayIcon = new TrayIconService();
            _trayIcon.ProtectionEnabled = _monitorService.IsInitialServerConfigured;
            _trayIcon.ShowWindowRequested += () => DispatcherQueue.TryEnqueue(RestoreFromTray);
            _trayIcon.MaintenanceExitRequested += () => DispatcherQueue.TryEnqueue(PromptMaintenanceExitAsync);
            _trayIcon.Start("PC 사용시간 관리");

            // 최초 서버 설정이 완료된 경우에만 강력한 보호 기능(종료 방지/Watchdog/자동 실행/키보드 훅) 활성화
            if (_monitorService.IsInitialServerConfigured)
            {
                ActivateProtectionFeatures();
            }
            else
            {
                SimpleLogger.Log("[InitialSetup] 최초 서버 설정 전이므로 종료 방지 및 보호 기능을 비활성 상태로 유지합니다.");
            }

            // UI 초기값 바인딩
            TxtApiUrl.Text = _monitorService.BaseApiUrl;
            TxtMacInfo.Text = $"MAC: {_monitorService.TargetMac}";
            UpdatePairingStatusUi();
            UpdateServerLockUi(_monitorService.IsServerUrlLocked);
            _isServerGaming = _monitorService.CurrentTimeState.IsGaming;
            RefreshPauseButtonState();
            Chk30Min.IsChecked = _settings.Enable30Min;
            Chk15Min.IsChecked = _settings.Enable15Min;
            Chk10Min.IsChecked = _settings.Enable10Min;
            Chk5Min.IsChecked = _settings.Enable5Min;
            SldVolume.Value = _settings.VolumePercent;
            TxtVolumeValue.Text = $"{_settings.VolumePercent}%";

            _monitorService.Start();
        }

        private void SetWindowPositionAndSize(int width, int height)
        {
            string iconPath = Path.Combine(AppContext.BaseDirectory, "icon.ico");
            if (File.Exists(iconPath))
            {
                _appWindow.SetIcon(iconPath);
            }

            if (AppWindowTitleBar.IsCustomizationSupported())
            {
                var titleBar = _appWindow.TitleBar;
                titleBar.ExtendsContentIntoTitleBar = true;
                titleBar.ButtonBackgroundColor = Colors.Transparent;
                titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
            }

            if (_appWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.IsMinimizable = false;
                presenter.IsMaximizable = false;
                presenter.IsResizable = false;
                presenter.IsAlwaysOnTop = false;
            }

            DisplayArea displayArea = DisplayArea.GetFromWindowId(_appWindow.Id, DisplayAreaFallback.Primary);
            var workArea = displayArea.WorkArea;

            double scale = GetWindowScale();
            _lastScale = scale;

            int scaledWidth = ScaleForDpi(width, scale);
            int scaledHeight = ScaleForDpi(height, scale);
            int margin = ScaleForDpi(20, scale);

            _appWindow.ResizeClient(new Windows.Graphics.SizeInt32(scaledWidth, scaledHeight));

            var actualSize = _appWindow.Size;
            int posX = workArea.X + workArea.Width - actualSize.Width - margin;
            int posY = workArea.Y + margin;

            _appWindow.Move(new Windows.Graphics.PointInt32(posX, posY));
        }

        private double GetWindowScale()
        {
            if (RootGrid.XamlRoot != null && RootGrid.XamlRoot.RasterizationScale > 0)
            {
                return RootGrid.XamlRoot.RasterizationScale;
            }

            uint dpi = NativeWin32.GetDpiForWindow(_hWnd);
            return dpi > 0 ? dpi / 96.0 : 1.0;
        }

        private static int ScaleForDpi(int logicalPixels, double scale)
        {
            return (int)Math.Round(logicalPixels * scale);
        }

        private void RootGrid_Loaded(object sender, RoutedEventArgs e)
        {
            if (RootGrid.XamlRoot != null)
            {
                RootGrid.XamlRoot.Changed += XamlRoot_Changed;
                ApplyWindowSizeForCurrentDpi();
            }
        }

        private void XamlRoot_Changed(XamlRoot sender, XamlRootChangedEventArgs args)
        {
            ApplyWindowSizeForCurrentDpi();
        }

        private void ApplyWindowSizeForCurrentDpi()
        {
            double scale = GetWindowScale();
            if (Math.Abs(scale - _lastScale) < 0.001)
            {
                return;
            }

            _lastScale = scale;
            int logicalHeight = _isChatExpanded ? ExpandedWindowHeight : CollapsedWindowHeight;
            ResizeKeepingInWorkArea(WindowWidth, logicalHeight, scale);
        }

        private void ResizeKeepingInWorkArea(int logicalWidth, int logicalHeight, double scale)
        {
            int scaledWidth = ScaleForDpi(logicalWidth, scale);
            int scaledHeight = ScaleForDpi(logicalHeight, scale);

            _appWindow.ResizeClient(new Windows.Graphics.SizeInt32(scaledWidth, scaledHeight));

            var actualSize = _appWindow.Size;
            var pos = _appWindow.Position;
            DisplayArea displayArea = DisplayArea.GetFromWindowId(_appWindow.Id, DisplayAreaFallback.Primary);
            var workArea = displayArea.WorkArea;

            int posX = pos.X;
            int posY = pos.Y;

            if (posX + actualSize.Width > workArea.X + workArea.Width)
            {
                posX = workArea.X + workArea.Width - actualSize.Width;
            }
            if (posX < workArea.X)
            {
                posX = workArea.X;
            }
            if (posY + actualSize.Height > workArea.Y + workArea.Height)
            {
                posY = workArea.Y + workArea.Height - actualSize.Height;
            }
            if (posY < workArea.Y)
            {
                posY = workArea.Y;
            }

            _appWindow.Move(new Windows.Graphics.PointInt32(posX, posY));
        }

        private void OnStatusUpdated(ClientStatusResponse data)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                UpdateClientHeader(data.Name, data.LastBootedAt);
            });
        }

        private void OnTimeStateUpdated(RemainingTimeState state)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                UpdateClientHeader(state.ClientName, state.LastBootedAt);

                string effectiveText = RemainingTimeState.FormatHoursMinutes(state.DisplayEffectiveSeconds);
                string nominalText = RemainingTimeState.FormatHoursMinutes(state.DisplayNominalSeconds);
                string badgeText = state.FormatMultiplierBadge();

                TxtEffectiveRemainingTime.Text = effectiveText;
                TxtNominalRemainingTime.Text = $"남은 시간 {nominalText}";
                TxtMultiplierStatus.Text = badgeText;

                if (state.IsGaming)
                {
                    MultiplierStatusBadge.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(51, 245, 158, 11));
                    MultiplierStatusBadge.BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 245, 158, 11));
                    TxtMultiplierStatus.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 252, 211, 77));
                }
                else
                {
                    MultiplierStatusBadge.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(51, 37, 99, 235));
                    MultiplierStatusBadge.BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 96, 165, 250));
                    TxtMultiplierStatus.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 147, 197, 253));
                }

                _trayIcon.UpdateTooltip(state.FormatTrayTooltip());

                if (_isServerGaming != state.IsGaming)
                {
                    _isServerGaming = state.IsGaming;
                }

                RefreshPauseButtonState(state);

                foreach (var lockWin in _lockWindows)
                {
                    lockWin.UpdateTimeSummary(state);
                }
            });
        }

        private void UpdateClientHeader(string? name, string? lastBootedAt)
        {
            TxtClientName.Text = string.IsNullOrWhiteSpace(name)
                ? "사용 시간"
                : $"{name}님 사용시간";

            if (DateTime.TryParse(lastBootedAt, out DateTime bootTime))
            {
                TimeSpan uptime = DateTime.Now - bootTime;
                if (uptime < TimeSpan.Zero) uptime = TimeSpan.Zero;

                TxtUptime.Text = uptime.TotalHours >= 1
                    ? $"{(int)uptime.TotalHours}시간 {uptime.Minutes}분"
                    : $"{uptime.Minutes}분";
            }
            else
            {
                TxtUptime.Text = "-";
            }
        }

        private void OnServerUrlChanged(string newUrl)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                TxtApiUrl.Text = newUrl;
            });
        }

        private void OnServerUrlLockChanged(bool isLocked)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                UpdateServerLockUi(isLocked);
            });
        }

        private void OnInitialServerConfiguredChanged(bool isConfigured)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (isConfigured)
                {
                    ActivateProtectionFeatures();
                }
                else
                {
                    DeactivateProtectionFeatures();
                }

                UpdateServerLockUi(_monitorService.IsServerUrlLocked);
                UpdateResetPairingUi();
            });
        }

        private void ActivateProtectionFeatures()
        {
            if (_protectionActivated) return;
            _protectionActivated = true;

            _keyboardHook.Start();
            _tamperProtection.Start(_settings.AutoStartEnabled);
            _trayIcon.ProtectionEnabled = true;

            SimpleLogger.Log("[TamperProtection] 최초 서버 설정 완료 - 종료 방지 및 보호 기능 활성화");
        }

        private void DeactivateProtectionFeatures()
        {
            if (!_protectionActivated) return;
            _protectionActivated = false;

            CloseLockWindows();
            _keyboardHook.BlockSystemShortcuts = false;
            _tamperProtection.DeactivateForPairingReset();
            _trayIcon.ProtectionEnabled = false;

            SimpleLogger.Log("[TamperProtection] 연동 초기화 - 종료 방지 및 보호 기능 비활성화");
        }

        private void OnPairingSucceeded()
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                UpdatePairingStatusUi();
                UpdateResetPairingUi();
            });
        }

        private void OnPairingReset()
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                UpdatePairingStatusUi();
                UpdateServerLockUi(_monitorService.IsServerUrlLocked);
                UpdateResetPairingUi();
                RefreshPauseButtonState();
            });
        }

        private void OnConnectionHealthChanged(bool isHealthy)
        {
            DispatcherQueue.TryEnqueue(UpdateResetPairingUi);
        }

        private void ApiSettingsFlyout_Opening(object? sender, object e)
        {
            UpdatePairingStatusUi();
            UpdateServerLockUi(_monitorService.IsServerUrlLocked);
            UpdateResetPairingUi();
        }

        private void UpdateResetPairingUi()
        {
            bool hasPairing = _monitorService.IsInitialServerConfigured || _monitorService.HasClientApiToken;
            if (!hasPairing)
            {
                BtnResetPairing.Visibility = Visibility.Collapsed;
                TxtResetPairingHint.Visibility = Visibility.Collapsed;
                return;
            }

            BtnResetPairing.Visibility = Visibility.Visible;
            TxtResetPairingHint.Visibility = Visibility.Visible;

            bool isOffline = !_monitorService.IsConnectionHealthy;
            BtnResetPairing.IsEnabled = isOffline;
            TxtResetPairingHint.Text = isOffline
                ? "서버와 통신되지 않아 연동을 초기화할 수 있습니다."
                : "서버와 연결된 상태에서는 연동 초기화가 비활성화됩니다.";
        }

        private void UpdatePairingStatusUi()
        {
            if (!_monitorService.HasClientApiToken)
            {
                TxtPairStatus.Text = "연동 상태: 미연동 (서버에서 발급된 6자리 OTP 입력 후 연동)";
                return;
            }

            string pcLabel = string.IsNullOrWhiteSpace(_monitorService.PairedPcName)
                ? "연동됨"
                : $"연동됨 ({_monitorService.PairedPcName})";
            string storeLabel = _monitorService.IsAdminCredentialStorageActive
                ? "보안: 관리자 전용 DPAPI"
                : "보안: 사용자 DPAPI";
            string? fp = _monitorService.DiscoveryPublicKeyFingerprint;
            string keyLabel = string.IsNullOrWhiteSpace(fp)
                ? "공개키: 미핀닝"
                : $"공개키: {fp}";

            TxtPairStatus.Text = $"{pcLabel} · {storeLabel}\n{keyLabel}";
        }

        private void UpdateServerLockUi(bool isLocked)
        {
            TxtApiUrl.IsReadOnly = isLocked;
            TxtPairOtp.IsEnabled = !isLocked;
            BtnPairServer.IsEnabled = !isLocked;
            BtnSaveApiUrl.IsEnabled = !isLocked;
            BtnDiscoverServer.IsEnabled = !isLocked;
            BtnUnlockServer.Visibility = isLocked ? Visibility.Visible : Visibility.Collapsed;
            TxtServerLockStatus.Text = isLocked
                ? "잠금됨: OTP 인증 후 변경 가능"
                : (_monitorService.IsInitialServerConfigured
                    ? "잠금 해제됨: 변경/재연동 시 자동 재잠금"
                    : "초기 설정 모드 (연동 전까지 보호 기능 비활성)");
        }

        private void OnPauseQuotaChanged(int remaining, int max)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                RefreshPauseButtonState();
            });
        }

        private void RefreshPauseButtonState(RemainingTimeState? state = null)
        {
            state ??= _monitorService.CurrentTimeState;

            bool isGaming = IsGameActive;
            bool hasServerPauseState = state.HasServerPauseState;
            int remaining = state.PauseRemainingCount;
            int daily = state.DailyPauseCount;
            bool isPaused = state.IsPaused;

            if (_pauseRequestInFlight)
            {
                TxtPauseButtonLabel.Text = "일시정지 요청 중...";
                BtnPause.IsEnabled = false;
                return;
            }

            if (isPaused)
            {
                string elapsed = RemainingTimeState.FormatMinutesSeconds(state.DisplayPauseElapsedSeconds);
                TxtPauseButtonLabel.Text = $"일시정지 중 ({elapsed} 경과)";
                BtnPause.IsEnabled = false;
                return;
            }

            if (isGaming)
            {
                TxtPauseButtonLabel.Text = "게임 중에는 일시정지 불가";
                BtnPause.IsEnabled = false;
                return;
            }

            if (!hasServerPauseState)
            {
                TxtPauseButtonLabel.Text = "사용시간 일시정지 (-/-)";
                BtnPause.IsEnabled = false;
                return;
            }

            if (remaining <= 0)
            {
                TxtPauseButtonLabel.Text = $"일시정지 횟수 소진 ({remaining}/{daily}회)";
                BtnPause.IsEnabled = false;
                return;
            }

            TxtPauseButtonLabel.Text = $"사용시간 일시정지 ({remaining}/{daily}회 남음)";
            BtnPause.IsEnabled = true;
        }

        private void OnTelemetryUpdated(ProcessSnapshotResult snapshot)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_isLocalGameRunning != snapshot.IsGameRunning)
                {
                    _isLocalGameRunning = snapshot.IsGameRunning;
                    RefreshPauseButtonState();
                }

                if (snapshot.IsGameRunning)
                {
                    GameStatusBadge.Visibility = Visibility.Visible;
                    TxtGameStatus.Text = $"게임 실행 감지: {string.Join(", ", snapshot.DetectedGames)}";
                }
                else
                {
                    GameStatusBadge.Visibility = Visibility.Collapsed;
                }
            });
        }

        private void OnPauseStateChanged(bool isPaused)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (isPaused)
                {
                    ShowLockWindows();
                }
                else
                {
                    CloseLockWindows();
                }
            });
        }

        private void ShowLockWindows()
        {
            if (!_monitorService.IsInitialServerConfigured)
            {
                SimpleLogger.Log("[PauseLock] 최초 서버 설정 전이므로 화면 잠금을 생략합니다.");
                return;
            }

            if (_lockWindows.Count > 0) return;

            _keyboardHook.BlockSystemShortcuts = true;

            var currentState = _monitorService.CurrentTimeState;
            var monitors = PauseLockWindow.GetAllMonitors();
            foreach (var (bounds, isPrimary) in monitors)
            {
                var lockWin = new PauseLockWindow(bounds, isPrimary);
                lockWin.UpdateTimeSummary(currentState);
                lockWin.ResumeRequested += async () =>
                {
                    PauseActionResult result = await _monitorService.ResumeAsync();
                    if (!result.Ok && !string.IsNullOrWhiteSpace(result.ErrorMessage))
                    {
                        _monitorService.ShowToastNotification("일시정지 해제 실패", result.ErrorMessage);
                    }
                };
                _lockWindows.Add(lockWin);
                lockWin.ShowAndLock();
            }

            SimpleLogger.Log($"[PauseLock] 전체 모니터 잠금 시작 (모니터 수: {_lockWindows.Count})");
        }

        private void CloseLockWindows()
        {
            _keyboardHook.BlockSystemShortcuts = false;

            foreach (var lockWin in _lockWindows)
            {
                lockWin.ForceClose();
            }
            _lockWindows.Clear();

            SimpleLogger.Log("[PauseLock] 잠금 해제 완료");
        }

        private void OnChatMessageReceived(ChatMessageDto msg)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                bool isClient = msg.IsFromClient;
                string timeText = FormatChatTime(msg.DisplayTimestamp);
                string senderLabel = isClient
                    ? "나"
                    : (string.IsNullOrWhiteSpace(msg.Sender) ? "관리자" : msg.Sender);

                _chatItems.Add(new ChatDisplayItem
                {
                    MessageId = msg.Id ?? string.Empty,
                    Header = $"{senderLabel} · {timeText}",
                    Content = msg.DisplayText,
                    BubbleAlignment = isClient ? HorizontalAlignment.Right : HorizontalAlignment.Left,
                    BubbleBackground = isClient
                        ? new SolidColorBrush(Windows.UI.Color.FromArgb(180, 37, 99, 235))
                        : new SolidColorBrush(Windows.UI.Color.FromArgb(180, 55, 65, 81))
                });

                if (_chatItems.Count > 0)
                {
                    ChatListView.ScrollIntoView(_chatItems[_chatItems.Count - 1]);
                }

                // 접혀 있는 상태에서 수신된 외부 메시지는 미확인 카운트 증가
                if (!isClient && !_isChatExpanded)
                {
                    _unreadMessageCount++;
                    UpdateUnreadBadge();
                }
            });
        }

        private void OnChatMessageSendFailed(string messageId, string errorReason)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                for (int i = _chatItems.Count - 1; i >= 0; i--)
                {
                    if (_chatItems[i].MessageId == messageId)
                    {
                        var failed = _chatItems[i];
                        _chatItems[i] = new ChatDisplayItem
                        {
                            MessageId = failed.MessageId,
                            Header = $"{failed.Header} · 전송 실패",
                            Content = failed.Content,
                            BubbleAlignment = HorizontalAlignment.Right,
                            BubbleBackground = new SolidColorBrush(Windows.UI.Color.FromArgb(200, 185, 28, 28))
                        };
                        break;
                    }
                }

                _monitorService.ShowToastNotification("메시지 전송 실패", $"서버로 전송하지 못했습니다 ({errorReason}).");
            });
        }

        private void UpdateUnreadBadge()
        {
            if (_unreadMessageCount > 0)
            {
                UnreadBadge.Visibility = Visibility.Visible;
                TxtUnreadCount.Text = _unreadMessageCount > 99 ? "99+" : _unreadMessageCount.ToString();
            }
            else
            {
                UnreadBadge.Visibility = Visibility.Collapsed;
                TxtUnreadCount.Text = "0";
            }
        }

        private void BtnToggleChat_Click(object sender, RoutedEventArgs e)
        {
            SetChatExpanded(!_isChatExpanded);
        }

        private void SetChatExpanded(bool expand)
        {
            _isChatExpanded = expand;
            ChatPanel.Visibility = expand ? Visibility.Visible : Visibility.Collapsed;
            IconChatChevron.Glyph = expand ? "\uE70E" : "\uE70D"; // 위/아래 화살표

            int targetHeight = expand ? ExpandedWindowHeight : CollapsedWindowHeight;
            double scale = GetWindowScale();
            _lastScale = scale;
            ResizeKeepingInWorkArea(WindowWidth, targetHeight, scale);

            if (expand)
            {
                _unreadMessageCount = 0;
                UpdateUnreadBadge();
                if (_chatItems.Count > 0)
                {
                    ChatListView.ScrollIntoView(_chatItems[_chatItems.Count - 1]);
                }
            }
        }

        public void OpenChatPanel()
        {
            RestoreFromTray();
            SetChatExpanded(true);
        }

        public void RestoreAndActivate()
        {
            RestoreFromTray();
        }

        private static string FormatChatTime(string? raw)
        {
            if (DateTime.TryParse(raw, out DateTime dt))
            {
                return dt.ToString("HH:mm");
            }
            return string.IsNullOrWhiteSpace(raw) ? DateTime.Now.ToString("HH:mm") : raw;
        }

        private async void BtnPause_Click(object sender, RoutedEventArgs e)
        {
            if (IsGameActive || _pauseRequestInFlight) return;

            var state = _monitorService.CurrentTimeState;
            if (!state.IsPaused && state.HasServerPauseState && state.PauseRemainingCount <= 0)
            {
                _monitorService.ShowToastNotification("일시정지 제한", "오늘의 일시정지 횟수를 모두 사용했습니다.");
                RefreshPauseButtonState(state);
                return;
            }

            _pauseRequestInFlight = true;
            RefreshPauseButtonState(state);
            try
            {
                PauseActionResult result = await _monitorService.PauseAsync();
                if (!result.Ok)
                {
                    string title = result.IsQuotaExhausted ? "일시정지 횟수 소진" : "일시정지 실패";
                    _monitorService.ShowToastNotification(
                        title,
                        !string.IsNullOrWhiteSpace(result.ErrorMessage)
                            ? result.ErrorMessage
                            : "일시정지 요청을 처리하지 못했습니다.");
                }
            }
            finally
            {
                _pauseRequestInFlight = false;
                RefreshPauseButtonState();
            }
        }

        private async void BtnDiscoverServer_Click(object sender, RoutedEventArgs e)
        {
            if (_monitorService.IsServerUrlLocked)
            {
                _monitorService.ShowToastNotification("서버 탐색 불가", "서버 주소가 잠겨 있습니다. OTP 인증 후 탐색하세요.");
                return;
            }

            bool found = await _monitorService.TryDiscoverServerAsync();
            if (found)
            {
                TxtApiUrl.Text = _monitorService.BaseApiUrl;
                _monitorService.ShowToastNotification("서버 탐색", $"서버를 찾았습니다: {_monitorService.BaseApiUrl}");
            }
            else
            {
                _monitorService.ShowToastNotification("서버 탐색", "서버를 찾지 못했습니다. 기존 주소를 유지합니다.");
            }
        }

        private async void BtnPairServer_Click(object sender, RoutedEventArgs e)
        {
            if (_monitorService.IsServerUrlLocked)
            {
                _monitorService.ShowToastNotification("연동 불가", "서버 설정이 잠겨 있습니다. OTP 인증으로 잠금을 해제하세요.");
                return;
            }

            string url = TxtApiUrl.Text.Trim();
            string otp = TxtPairOtp.Password.Trim();

            BtnPairServer.IsEnabled = false;
            try
            {
                PairResult result = await _monitorService.PairWithOtpAsync(url, otp);
                if (result.Ok)
                {
                    TxtPairOtp.Password = string.Empty;
                    UpdatePairingStatusUi();
                    ApiSettingsFlyout.Hide();
                    _monitorService.ShowToastNotification(
                        "서버 연동 완료",
                        result.Message ?? "PC 자동 연동이 완료되었습니다.");
                }
                else
                {
                    string title = result.IsRateLimited ? "요청 제한" : "연동 실패";
                    _monitorService.ShowToastNotification(
                        title,
                        result.Message ?? "OTP 연동을 완료하지 못했습니다.");
                }
            }
            finally
            {
                BtnPairServer.IsEnabled = !_monitorService.IsServerUrlLocked;
            }
        }

        private void BtnSaveApiUrl_Click(object sender, RoutedEventArgs e)
        {
            string newUrl = TxtApiUrl.Text.Trim();
            if (string.IsNullOrEmpty(newUrl)) return;

            if (_monitorService.IsServerUrlLocked)
            {
                _monitorService.ShowToastNotification("저장 실패", "서버 설정이 잠겨 있습니다. OTP 인증 후 잠금을 해제하세요.");
                return;
            }

            if (_monitorService.UpdateBaseApiUrl(newUrl))
            {
                ApiSettingsFlyout.Hide();
            }
            else
            {
                _monitorService.ShowToastNotification("저장 실패", "잠겨 있거나 올바른 http/https 주소가 아닙니다.");
            }
        }

        private async void BtnResetPairing_Click(object sender, RoutedEventArgs e)
        {
            ApiSettingsFlyout.Hide();
            if (_maintenanceDialogOpen || RootGrid.XamlRoot == null) return;
            _maintenanceDialogOpen = true;

            try
            {
                // 클릭 시점에 서버 통신 가능 여부를 실시간으로 다시 확인
                bool reachable = await _monitorService.CheckServerReachabilityAsync();
                if (reachable)
                {
                    UpdateResetPairingUi();
                    _monitorService.ShowToastNotification(
                        "초기화 불가",
                        "서버와 통신이 가능하여 연동을 초기화할 수 없습니다. OTP로 잠금 해제를 이용하세요.");
                    return;
                }

                var dialog = new ContentDialog
                {
                    XamlRoot = RootGrid.XamlRoot,
                    Title = "연동 초기화 (오프라인)",
                    Content = new TextBlock
                    {
                        Text = "서버와 통신할 수 없는 상태입니다.\n연동을 초기화하면 현재 서버 정보와 인증 정보가 삭제되며, 다시 연결하려면 관리자 OTP가 필요합니다.\n\n계속하시겠습니까?",
                        TextWrapping = TextWrapping.Wrap
                    },
                    PrimaryButtonText = "초기화",
                    CloseButtonText = "취소",
                    DefaultButton = ContentDialogButton.Close
                };

                var result = await dialog.ShowAsync();
                if (result != ContentDialogResult.Primary)
                {
                    return;
                }

                var (ok, message, _) = await _monitorService.ResetPairingWhenOfflineAsync();
                _monitorService.ShowToastNotification(
                    ok ? "연동 초기화 완료" : "초기화 불가",
                    message);
            }
            finally
            {
                _maintenanceDialogOpen = false;
                UpdateResetPairingUi();
            }
        }

        private async void BtnUnlockServer_Click(object sender, RoutedEventArgs e)
        {
            ApiSettingsFlyout.Hide();
            if (_maintenanceDialogOpen || RootGrid.XamlRoot == null) return;
            _maintenanceDialogOpen = true;

            try
            {
                var tokenBox = new PasswordBox
                {
                    PlaceholderText = "OTP 6자리"
                };

                var dialogContent = new StackPanel
                {
                    Spacing = 8,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = "서버 주소를 변경하거나 다시 탐색하려면 OTP를 입력하세요.",
                            TextWrapping = TextWrapping.Wrap
                        },
                        tokenBox
                    }
                };

                TimeSpan cooldown = _monitorService.GetMaintenanceExitCooldownRemaining();
                if (cooldown > TimeSpan.Zero)
                {
                    dialogContent.Children.Add(new TextBlock
                    {
                        Text = $"서버 요청 제한 중 ({(int)Math.Ceiling(cooldown.TotalSeconds)}초 남음). 잠시 후 다시 시도하세요.",
                        TextWrapping = TextWrapping.Wrap,
                        Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 251, 191, 36))
                    });
                }

                var dialog = new ContentDialog
                {
                    XamlRoot = RootGrid.XamlRoot,
                    Title = "서버 주소 잠금 해제",
                    Content = dialogContent,
                    PrimaryButtonText = "잠금 해제",
                    CloseButtonText = "취소",
                    DefaultButton = ContentDialogButton.Primary
                };

                var result = await dialog.ShowAsync();
                if (result == ContentDialogResult.Primary)
                {
                    string token = tokenBox.Password.Trim();
                    MaintenanceExitVerifyResult verifyResult = await _monitorService.VerifyMaintenanceExitTokenAsync(token);
                    if (verifyResult.Ok)
                    {
                        _monitorService.UnlockServerUrl();
                        _monitorService.ShowToastNotification("잠금 해제", "3분 동안 서버 주소를 변경하고 저장할 수 있습니다.");
                        DispatcherQueue.TryEnqueue(() =>
                        {
                            ApiSettingsFlyout.ShowAt(BtnSettings);
                            TxtApiUrl.Focus(FocusState.Programmatic);
                            TxtApiUrl.SelectAll();
                        });
                    }
                    else
                    {
                        string title = verifyResult.IsRateLimited ? "요청 제한" : "인증 실패";
                        string message = !string.IsNullOrWhiteSpace(verifyResult.Message)
                            ? verifyResult.Message
                            : "올바르지 않은 OTP입니다.";
                        _monitorService.ShowToastNotification(title, message);
                    }
                }
            }
            finally
            {
                _maintenanceDialogOpen = false;
            }
        }

        private void OnAlertSettingChanged(object sender, RoutedEventArgs e)
        {
            if (_monitorService == null) return;

            _monitorService.Enable30Min = Chk30Min.IsChecked ?? false;
            _monitorService.Enable15Min = Chk15Min.IsChecked ?? false;
            _monitorService.Enable10Min = Chk10Min.IsChecked ?? false;
            _monitorService.Enable5Min = Chk5Min.IsChecked ?? false;
            _monitorService.SaveAlertSettings();
        }

        private void SldVolume_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
        {
            int volumePercent = (int)e.NewValue;
            if (TxtVolumeValue != null)
            {
                TxtVolumeValue.Text = $"{volumePercent}%";
            }
            _monitorService?.SetVolume(volumePercent);
        }

        private void BtnTestAudio_Click(object sender, RoutedEventArgs e)
        {
            _monitorService?.TestNotification("30분", "30분.mp3");
        }

        private async void BtnSendChat_Click(object sender, RoutedEventArgs e)
        {
            await SendCurrentChatAsync();
        }

        private async void TxtChatInput_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Enter)
            {
                e.Handled = true;
                await SendCurrentChatAsync();
            }
        }

        private async System.Threading.Tasks.Task SendCurrentChatAsync()
        {
            string text = TxtChatInput.Text.Trim();
            if (string.IsNullOrEmpty(text)) return;

            TxtChatInput.Text = string.Empty;
            await _monitorService.SendChatMessageAsync(text);
        }

        private void RestoreFromTray()
        {
            NativeWin32.ShowWindow(_hWnd, NativeWin32.SW_RESTORE);
            NativeWin32.SetForegroundWindow(_hWnd);
            Activate();
        }

        private void Window_Closed(object sender, WindowEventArgs args)
        {
            if (_allowRealExit)
            {
                return;
            }

            // X 버튼 / Alt+F4 시 종료하지 않고 최소화
            args.Handled = true;
            if (_appWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.Minimize();
            }
        }

        private void OnMaintenanceShortcutPressed()
        {
            DispatcherQueue.TryEnqueue(PromptMaintenanceExitAsync);
        }

        private void OnMaintenanceExitAuthorized()
        {
            DispatcherQueue.TryEnqueue(() => PerformMaintenanceExit("server_authorized"));
        }

        private async void PromptMaintenanceExitAsync()
        {
            if (!_monitorService.IsInitialServerConfigured)
            {
                PerformMaintenanceExit("initial_setup_exit");
                return;
            }

            if (_maintenanceDialogOpen || RootGrid.XamlRoot == null) return;
            _maintenanceDialogOpen = true;

            try
            {
                RestoreFromTray();

                var tokenBox = new PasswordBox
                {
                    PlaceholderText = "OTP 6자리"
                };

                var dialogContent = new StackPanel
                {
                    Spacing = 8,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = "클라이언트와 보호 프로그램을 함께 종료하려면 OTP를 입력하세요.",
                            TextWrapping = TextWrapping.Wrap
                        },
                        tokenBox
                    }
                };

                TimeSpan cooldown = _monitorService.GetMaintenanceExitCooldownRemaining();
                if (cooldown > TimeSpan.Zero)
                {
                    dialogContent.Children.Add(new TextBlock
                    {
                        Text = $"서버 요청 제한 중 ({(int)Math.Ceiling(cooldown.TotalSeconds)}초 남음). 잠시 후 다시 시도하세요.",
                        TextWrapping = TextWrapping.Wrap,
                        Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 251, 191, 36))
                    });
                }

                var dialog = new ContentDialog
                {
                    XamlRoot = RootGrid.XamlRoot,
                    Title = "관리자 종료",
                    Content = dialogContent,
                    PrimaryButtonText = "종료",
                    CloseButtonText = "취소",
                    DefaultButton = ContentDialogButton.Primary
                };

                var result = await dialog.ShowAsync();
                if (result == ContentDialogResult.Primary)
                {
                    string token = tokenBox.Password.Trim();
                    MaintenanceExitVerifyResult verifyResult = await _monitorService.VerifyMaintenanceExitTokenAsync(token);
                    if (verifyResult.Ok)
                    {
                        PerformMaintenanceExit("token_verified");
                    }
                    else
                    {
                        string title = verifyResult.IsRateLimited ? "요청 제한" : "인증 실패";
                        string message = !string.IsNullOrWhiteSpace(verifyResult.Message)
                            ? verifyResult.Message
                            : "올바르지 않은 OTP입니다.";
                        _monitorService.ShowToastNotification(title, message);
                    }
                }
            }
            finally
            {
                _maintenanceDialogOpen = false;
            }
        }

        private void PerformMaintenanceExit(string reason)
        {
            SimpleLogger.Log($"[App] 유지보수 정상 종료 수행: {reason}");
            _allowRealExit = true;

            CloseLockWindows();
            _monitorService.Stop();
            _keyboardHook.Dispose();
            _tamperProtection.BeginMaintenanceExit(reason);
            _trayIcon.Dispose();
            App.UnregisterNotificationsSafe();

            Close();
            Application.Current.Exit();
        }
    }
}

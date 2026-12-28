using Microsoft.UI.Xaml;
using Microsoft.Windows.AppNotifications;
using System;
using System.Threading;

namespace pc_control_client
{
    public partial class App : Application
    {
        private const string SingleInstanceMutexName = @"Local\PCControlClientMainMutex";
        private Mutex? _singleInstanceMutex;
        private MainWindow? _window;

        public App()
        {
            InitializeComponent();
        }

        protected override void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
        {
            _singleInstanceMutex = new Mutex(true, SingleInstanceMutexName, out bool createdNew);
            if (!createdNew)
            {
                Exit();
                return;
            }

            try
            {
                // Unpackaged 앱 Toast 알림 등록 및 클릭 이벤트 연결
                AppNotificationManager.Default.NotificationInvoked += OnNotificationInvoked;
                AppNotificationManager.Default.Register();
            }
            catch (Exception ex)
            {
                SimpleLogger.Log($"[AppNotification] 등록 생략/실패: {ex.Message}");
            }

            _window = new MainWindow();
            _window.Activate();
        }

        private void OnNotificationInvoked(AppNotificationManager sender, AppNotificationActivatedEventArgs args)
        {
            if (args.Arguments.TryGetValue("action", out string? action) &&
                string.Equals(action, "open_chat", StringComparison.OrdinalIgnoreCase))
            {
                _window?.DispatcherQueue.TryEnqueue(() => _window.OpenChatPanel());
            }
            else
            {
                _window?.DispatcherQueue.TryEnqueue(() => _window.RestoreAndActivate());
            }
        }

        public static void UnregisterNotificationsSafe()
        {
            try
            {
                AppNotificationManager.Default.Unregister();
            }
            catch
            {
                // 무시
            }
        }
    }
}

using Microsoft.UI.Xaml;
using Microsoft.Win32;
using pc_control_client.Config;
using pc_control_client.Native;
using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;

namespace pc_control_client.Services
{
    /// <summary>
    /// 클라이언트 우회 방지 서비스:
    /// 1) 현재 프로세스 DACL 보호(비관리자 작업 관리자 종료 차단)
    /// 2) 별도 경량 Watchdog 프로세스 분리 실행 및 상호 감시
    /// 3) Windows 작업 스케줄러 1분 주기 복구 안전망 등록
    /// 4) HKCU Run 레지스트리 자동 실행 등록
    /// 5) 안전한 유지보수 종료 플래그 및 Named Pipe EXIT 전송
    /// </summary>
    public sealed class TamperProtectionService : IDisposable
    {
        private const string WatchdogProcessName = "pc-control-watchdog";
        private const string WatchdogExecutableName = "pc-control-watchdog.exe";
        private const string WatchdogPipeName = "PCControlWatchdogPipe";
        private const string AutoStartValueName = "PCControlClient";
        private const string WatchdogTaskName = "PCControlClientWatchdog";
        private const string RunRegistryPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";

        private readonly DispatcherTimer _guardTimer = new();
        private readonly string _ipcToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        private bool _maintenanceExitInProgress;
        private bool _scheduledTaskReady;
        private bool _isStarted;

        public bool IsStarted => _isStarted;

        public TamperProtectionService()
        {
            _guardTimer.Interval = TimeSpan.FromSeconds(2);
            _guardTimer.Tick += (s, e) => EnsureWatchdogRunning();
        }

        public void Start(bool enableAutoStart)
        {
            if (_isStarted) return;
            _isStarted = true;
            _maintenanceExitInProgress = false;

            // 이전 세션의 오래된 종료 플래그 정리
            ClearMaintenanceExitFlag();

            // 비관리자 작업 관리자 종료 방지 DACL 적용
            if (ProcessProtectionHelper.ApplySelfTerminationProtection(out string? daclError))
            {
                SimpleLogger.Log("[TamperProtection] 프로세스 종료 방지(DACL) 적용 완료");
            }
            else
            {
                SimpleLogger.Log($"[TamperProtection] 프로세스 종료 방지(DACL) 적용 실패: {daclError}");
            }

            if (enableAutoStart)
            {
                RegisterAutoStart();
            }

            RegisterScheduledTaskSafetyNet();
            EnsureWatchdogRunning();
            _guardTimer.Start();
        }

        public void Stop()
        {
            _guardTimer.Stop();
        }

        public void RegisterAutoStart()
        {
            try
            {
                string? exePath = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(exePath)) return;

                using var key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, writable: true);
                if (key == null) return;

                string expectedValue = $"\"{exePath}\"";
                var currentValue = key.GetValue(AutoStartValueName) as string;
                if (!string.Equals(currentValue, expectedValue, StringComparison.OrdinalIgnoreCase))
                {
                    key.SetValue(AutoStartValueName, expectedValue);
                    SimpleLogger.Log($"[TamperProtection] 자동 실행 등록 완료: {expectedValue}");
                }
            }
            catch (Exception ex)
            {
                SimpleLogger.LogError("[TamperProtection] 자동 실행 등록 실패", ex);
            }
        }

        public void UnregisterAutoStart()
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, writable: true);
                key?.DeleteValue(AutoStartValueName, throwOnMissingValue: false);
            }
            catch (Exception ex)
            {
                SimpleLogger.LogError("[TamperProtection] 자동 실행 해제 실패", ex);
            }
        }

        private void EnsureWatchdogRunning()
        {
            if (_maintenanceExitInProgress) return;

            try
            {
                var existing = Process.GetProcessesByName(WatchdogProcessName);
                bool running = existing.Length > 0;
                foreach (var p in existing) p.Dispose();

                if (running) return;

                string? watchdogPath = FindWatchdogExecutable();
                if (string.IsNullOrEmpty(watchdogPath))
                {
                    return;
                }

                // 1순위: 작업 스케줄러를 통해 실행 (부모 프로세스를 Task Scheduler로 분리해 '프로세스 트리 끝내기' 우회 차단)
                if (_scheduledTaskReady && TryRunScheduledTask())
                {
                    SimpleLogger.Log("[TamperProtection] 작업 스케줄러를 통해 Watchdog 분리 실행");
                    return;
                }

                // 2순위: cmd /c start를 이용한 간접 분리 실행 폴백
                string mainExePath = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "pc-control-client.exe");

                var psi = new ProcessStartInfo
                {
                    FileName = watchdogPath,
                    Arguments = $"--target \"{mainExePath}\" --ipc-token {_ipcToken}",
                    WorkingDirectory = Path.GetDirectoryName(watchdogPath) ?? AppContext.BaseDirectory,
                    UseShellExecute = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };

                Process.Start(psi);
                SimpleLogger.Log($"[TamperProtection] Watchdog 실행/재실행: {watchdogPath}");
            }
            catch (Exception ex)
            {
                SimpleLogger.LogError("[TamperProtection] Watchdog 실행 실패", ex);
            }
        }

        private void RegisterScheduledTaskSafetyNet()
        {
            try
            {
                string? watchdogPath = FindWatchdogExecutable();
                if (string.IsNullOrEmpty(watchdogPath))
                {
                    return;
                }

                string mainExePath = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "pc-control-client.exe");
                string taskRunCommand = $"\\\"{watchdogPath}\\\" --target \\\"{mainExePath}\\\" --ipc-token {_ipcToken}";

                // 1분마다 Watchdog을 실행하는 안전망 작업 등록 (이미 실행 중이면 Mutex로 즉시 종료)
                var psi = new ProcessStartInfo
                {
                    FileName = "schtasks.exe",
                    Arguments = $"/Create /F /TN \"{WatchdogTaskName}\" /SC MINUTE /MO 1 /TR \"{taskRunCommand}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };

                using var proc = Process.Start(psi);
                if (proc == null) return;

                proc.WaitForExit(5000);
                if (proc.ExitCode == 0)
                {
                    _scheduledTaskReady = true;
                    SimpleLogger.Log($"[TamperProtection] 작업 스케줄러 안전망 등록 완료: {WatchdogTaskName}");
                }
                else
                {
                    string stderr = proc.StandardError.ReadToEnd().Trim();
                    SimpleLogger.Log($"[TamperProtection] 작업 스케줄러 등록 실패(폴백 사용): code={proc.ExitCode}, {stderr}");
                }
            }
            catch (Exception ex)
            {
                SimpleLogger.LogError("[TamperProtection] 작업 스케줄러 등록 예외", ex);
            }
        }

        private static bool TryRunScheduledTask()
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "schtasks.exe",
                    Arguments = $"/Run /TN \"{WatchdogTaskName}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };

                using var proc = Process.Start(psi);
                if (proc == null) return false;

                proc.WaitForExit(3000);
                return proc.ExitCode == 0;
            }
            catch
            {
                return false;
            }
        }

        private static void DeleteScheduledTaskSafe()
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "schtasks.exe",
                    Arguments = $"/Delete /F /TN \"{WatchdogTaskName}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true
                };

                using var proc = Process.Start(psi);
                proc?.WaitForExit(3000);
            }
            catch
            {
                // 무시
            }
        }

        private static string? FindWatchdogExecutable()
        {
            string baseDir = AppContext.BaseDirectory;

            // 1. 배포 시 같은 폴더
            string sameDir = Path.Combine(baseDir, WatchdogExecutableName);
            if (File.Exists(sameDir)) return sameDir;

            // 2. 개발 빌드 시 형제 프로젝트 bin 경로 탐색
            var candidates = new[]
            {
                Path.GetFullPath(Path.Combine(baseDir, @"..\..\..\..\pc-control-watchdog\bin\x64\Debug\net8.0-windows", WatchdogExecutableName)),
                Path.GetFullPath(Path.Combine(baseDir, @"..\..\..\..\pc-control-watchdog\bin\x64\Release\net8.0-windows", WatchdogExecutableName)),
                Path.GetFullPath(Path.Combine(baseDir, @"..\..\..\..\pc-control-watchdog\bin\Debug\net8.0-windows", WatchdogExecutableName))
            };

            foreach (var c in candidates)
            {
                if (File.Exists(c)) return c;
            }

            return null;
        }

        public void BeginMaintenanceExit(string reason = "authorized")
        {
            _maintenanceExitInProgress = true;
            _guardTimer.Stop();

            if (!_isStarted)
            {
                return;
            }

            // 유지보수 정상 종료 시 작업 스케줄러 안전망 해제 (재실행 시 Start()에서 다시 등록)
            DeleteScheduledTaskSafe();

            try
            {
                Directory.CreateDirectory(ClientSettingsStore.AppDataDirectory);
                File.WriteAllText(
                    ClientSettingsStore.MaintenanceExitFlagPath,
                    $"{DateTimeOffset.UtcNow:o}|{_ipcToken}|{reason}"
                );
            }
            catch (Exception ex)
            {
                SimpleLogger.LogError("[TamperProtection] 종료 플래그 기록 실패", ex);
            }

            // Watchdog Named Pipe에 인증 토큰 포함 EXIT 전송
            try
            {
                using var client = new NamedPipeClientStream(".", WatchdogPipeName, PipeDirection.Out);
                client.Connect(500);
                using var writer = new StreamWriter(client, Encoding.UTF8) { AutoFlush = true };
                writer.WriteLine($"EXIT:{_ipcToken}:{reason}");
            }
            catch
            {
                // Watchdog가 이미 종료되었거나 플래그로 종료될 예정
            }
        }

        /// <summary>
        /// 오프라인 연동 초기화 시 보호 기능(Watchdog/스케줄러/타이머)을 해제하고,
        /// 추후 새 서버에 재연동할 때 다시 Start()할 수 있도록 상태를 초기화합니다.
        /// </summary>
        public void DeactivateForPairingReset()
        {
            BeginMaintenanceExit("pairing_reset");
            _isStarted = false;
            _scheduledTaskReady = false;
            SimpleLogger.Log("[TamperProtection] 연동 초기화로 보호 기능을 비활성화했습니다.");
        }

        private static void ClearMaintenanceExitFlag()
        {
            try
            {
                if (File.Exists(ClientSettingsStore.MaintenanceExitFlagPath))
                {
                    File.Delete(ClientSettingsStore.MaintenanceExitFlagPath);
                }
            }
            catch
            {
                // 무시
            }
        }

        public void Dispose()
        {
            Stop();
        }
    }
}

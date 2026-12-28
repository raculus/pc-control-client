using pc_control_client.Native;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;

namespace pc_control_watchdog;

internal static class Program
{
    private const string MutexName = @"Local\PCControlWatchdogMutex";
    private const string PipeName = "PCControlWatchdogPipe";
    private const string TargetProcessName = "pc-control-client";
    private const string TargetExecutableName = "pc-control-client.exe";

    private static readonly string AppDataDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PCControlClient"
    );

    private static readonly string MaintenanceFlagPath = Path.Combine(AppDataDir, "maintenance.exit");
    private static readonly string LogDir = Path.Combine(AppDataDir, "Logs");
    private static string? _expectedIpcToken;
    private static volatile bool _shouldExit;

    [STAThread]
    private static int Main(string[] args)
    {
        using var mutex = new Mutex(true, MutexName, out bool createdNew);
        if (!createdNew)
        {
            return 0; // 이미 실행 중
        }

        string targetExePath = ResolveTargetPath(args);
        _expectedIpcToken = ResolveIpcToken(args);
        Log($"Watchdog 시작. 감시 대상: {targetExePath} (IPC 토큰 검증={(!string.IsNullOrEmpty(_expectedIpcToken))})");

        if (ProcessProtectionHelper.ApplySelfTerminationProtection(out string? daclError))
        {
            Log("Watchdog 프로세스 종료 방지(DACL) 적용 완료.");
        }
        else
        {
            Log($"Watchdog 프로세스 종료 방지(DACL) 적용 실패: {daclError}");
        }

        using var cts = new CancellationTokenSource();
        var pipeTask = Task.Run(() => RunIpcServerAsync(cts.Token));

        try
        {
            while (!_shouldExit)
            {
                if (IsMaintenanceExitActive())
                {
                    Log("유지보수 종료 플래그 감지. Watchdog 종료.");
                    break;
                }

                if (!IsTargetRunning())
                {
                    TryStartTarget(targetExePath);
                }

                Thread.Sleep(1000);
            }
        }
        catch (Exception ex)
        {
            Log($"Watchdog 루프 예외: {ex.Message}");
        }
        finally
        {
            cts.Cancel();
            try { pipeTask.Wait(500); } catch { }
            Log("Watchdog 정상 종료.");
        }

        return 0;
    }

    private static string ResolveTargetPath(string[] args)
    {
        // --target <path> 인자 우선
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == "--target" && File.Exists(args[i + 1]))
            {
                return args[i + 1];
            }
        }

        // 같은 디렉터리 기준
        string sameDir = Path.Combine(AppContext.BaseDirectory, TargetExecutableName);
        if (File.Exists(sameDir))
        {
            return sameDir;
        }

        return sameDir;
    }

    private static bool IsTargetRunning()
    {
        try
        {
            var procs = Process.GetProcessesByName(TargetProcessName);
            bool running = procs.Length > 0;
            foreach (var p in procs) p.Dispose();
            return running;
        }
        catch
        {
            return false;
        }
    }

    private static void TryStartTarget(string exePath)
    {
        if (IsMaintenanceExitActive()) return;

        if (!File.Exists(exePath))
        {
            Log($"대상 실행 파일을 찾을 수 없음: {exePath}");
            return;
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                WorkingDirectory = Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory,
                UseShellExecute = true
            };
            Process.Start(psi);
            Log($"대상 프로세스 재실행 완료: {exePath}");
        }
        catch (Exception ex)
        {
            Log($"대상 프로세스 재실행 실패: {ex.Message}");
        }
    }

    private static string? ResolveIpcToken(string[] args)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == "--ipc-token" && !string.IsNullOrWhiteSpace(args[i + 1]))
            {
                return args[i + 1].Trim();
            }
        }
        return null;
    }

    private static bool VerifyIpcToken(string? candidate)
    {
        if (string.IsNullOrEmpty(_expectedIpcToken))
        {
            // 토큰이 주입되지 않은 단독 실행 모드에서는 하위 호환 유지
            return true;
        }
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        byte[] expected = Encoding.UTF8.GetBytes(_expectedIpcToken);
        byte[] actual = Encoding.UTF8.GetBytes(candidate.Trim());
        return CryptographicOperations.FixedTimeEquals(expected, actual);
    }

    private static bool IsMaintenanceExitActive()
    {
        try
        {
            if (!File.Exists(MaintenanceFlagPath)) return false;

            DateTime lastWriteUtc = File.GetLastWriteTimeUtc(MaintenanceFlagPath);
            // 2분 이내에 기록된 종료 플래그만 유효
            if ((DateTime.UtcNow - lastWriteUtc).TotalSeconds > 120)
            {
                File.Delete(MaintenanceFlagPath);
                return false;
            }

            if (!string.IsNullOrEmpty(_expectedIpcToken))
            {
                string content = File.ReadAllText(MaintenanceFlagPath).Trim();
                // 형식: <timestamp>|<token>|<reason>
                string[] parts = content.Split('|', 3);
                if (parts.Length < 2 || !VerifyIpcToken(parts[1]))
                {
                    Log("유효하지 않은 maintenance.exit 플래그 감지 - 무시하고 삭제");
                    File.Delete(MaintenanceFlagPath);
                    return false;
                }
            }

            return true;
        }
        catch
        {
            // 무시
        }

        return false;
    }

    private static async Task RunIpcServerAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && !_shouldExit)
        {
            try
            {
                using var server = new NamedPipeServerStream(
                    PipeName,
                    PipeDirection.In,
                    1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous
                );

                await server.WaitForConnectionAsync(ct);

                using var reader = new StreamReader(server, Encoding.UTF8);
                string? command = await reader.ReadLineAsync(ct);
                if (string.IsNullOrWhiteSpace(command))
                {
                    continue;
                }

                string trimmed = command.Trim();
                if (string.IsNullOrEmpty(_expectedIpcToken))
                {
                    if (string.Equals(trimmed, "EXIT", StringComparison.OrdinalIgnoreCase) ||
                        trimmed.StartsWith("EXIT:", StringComparison.OrdinalIgnoreCase))
                    {
                        Log("IPC EXIT 명령 수신. Watchdog 종료 요청.");
                        _shouldExit = true;
                        break;
                    }
                }
                else if (trimmed.StartsWith("EXIT:", StringComparison.OrdinalIgnoreCase))
                {
                    // 형식: EXIT:<token>:<reason>
                    string[] parts = trimmed.Split(':', 3);
                    if (parts.Length >= 2 && VerifyIpcToken(parts[1]))
                    {
                        Log("인증된 IPC EXIT 명령 수신. Watchdog 종료 요청.");
                        _shouldExit = true;
                        break;
                    }

                    Log("미인증 IPC EXIT 명령 거부.");
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Log($"IPC 오류: {ex.Message}");
                await Task.Delay(500, ct);
            }
        }
    }

    private static void Log(string message)
    {
        try
        {
            if (!Directory.Exists(LogDir))
            {
                Directory.CreateDirectory(LogDir);
            }

            string path = Path.Combine(LogDir, $"watchdog_{DateTime.Now:yyyy-MM-dd}.txt");
            File.AppendAllText(path, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}");
        }
        catch
        {
            // 로깅 오류 무시
        }
    }
}

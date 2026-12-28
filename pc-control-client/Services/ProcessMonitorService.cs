using pc_control_client.Native;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace pc_control_client.Services
{
    public class ProcessSnapshotResult
    {
        public ProcessUsageEntry? ActiveProcess { get; set; }
        public List<ProcessUsageEntry> MergedProcesses { get; set; } = new();
        public bool IsGameRunning { get; set; }
        public List<string> DetectedGames { get; set; } = new();
    }

    /// <summary>
    /// CPU / GPU(PDH GPU Engine) / 메모리 상위 3개 + 활성 창 프로세스 1개를 수집하고,
    /// 동일 PID를 병합한 뒤 게임 실행 여부를 판별합니다.
    /// 추가 NuGet 패키지 없이 순수 Win32 PDH API(pdh.dll)를 사용합니다.
    /// </summary>
    public class ProcessMonitorService : IDisposable
    {
        private readonly object _lock = new();
        private readonly Dictionary<int, TimeSpan> _prevCpuTimes = new();
        private DateTime _prevSampleTime = DateTime.UtcNow;

        private IntPtr _pdhQuery = IntPtr.Zero;
        private IntPtr _pdhGpuCounter = IntPtr.Zero;
        private bool _gpuPdhSupported = true;
        private bool _gpuPdhWarmedUp;

        private List<GameProcessRule> _gameRules = new();

        private static readonly Regex GpuPidRegex = new(@"pid_(\d+)_", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private const int TopProcessCount = 3;

        // 서버 목록에 없더라도 과도한 자원 점유 시 게임 의심으로 태깅할 기본 휴리스틱 임계값
        private const double DefaultHeuristicGpuPercent = 50.0;
        private const double DefaultHeuristicCpuPercent = 40.0;
        private const double DefaultHeuristicMemMb = 1800.0;

        // 상위 프로세스(CPU/GPU/MEM) 집계 및 휴리스틱 게임 감지에서 제외할 기본/비게임 프로세스
        private static readonly HashSet<string> IgnoredProcesses = new(StringComparer.OrdinalIgnoreCase)
        {
            // Windows 기본 / 시스템 / 셸
            "dwm",
            "csrss",
            "explorer",
            "Taskmgr",
            "winlogon",
            "wininit",
            "services",
            "lsass",
            "smss",
            "svchost",
            "sihost",
            "ctfmon",
            "conhost",
            "dllhost",
            "fontdrvhost",
            "audiodg",
            "spoolsv",
            "taskhostw",
            "backgroundTaskHost",
            "RuntimeBroker",
            "ShellExperienceHost",
            "StartMenuExperienceHost",
            "SearchHost",
            "SearchApp",
            "SearchUI",
            "SearchIndexer",
            "TextInputHost",
            "LockApp",
            "ApplicationFrameHost",
            "SystemSettings",
            "WindowsTerminal",
            "cmd",
            "powershell",
            "pwsh",
            "WmiPrvSE",
            "MsMpEng",
            "SecurityHealthService",
            "SecurityHealthSystray",
            "smartscreen",
            "Widgets",
            "WidgetService",
            "CrossDeviceService",
            "PhoneExperienceHost",
            "CompPkgSrv",
            "UserOOBEBroker",
            "MoUsoCoreWorker",
            "TiWorker",
            "TrustedInstaller",
            "WUDFHost",
            "dashost",
            "Registry",
            "Memory Compression",

            // 클라이언트 자체 프로세스
            "pc-control-client",
            "pc-control-watchdog",

            // 주요 웹 브라우저
            "chrome",
            "msedge",
            "msedgewebview2",
            "firefox",
            "brave",
            "opera",
            "vivaldi",
            "whale",
            "iexplore",
            "arc",

            // 메신저 / 일반 앱
            "discord",
            "kakaotalk"
        };

        public void UpdateGameRules(IEnumerable<GameProcessRule> rules)
        {
            lock (_lock)
            {
                _gameRules = rules
                    .Where(r => !string.IsNullOrWhiteSpace(r.ProcessName))
                    .ToList();
            }
        }

        public ProcessSnapshotResult CollectSnapshot()
        {
            var result = new ProcessSnapshotResult();
            var now = DateTime.UtcNow;
            double elapsedSeconds = Math.Max((now - _prevSampleTime).TotalSeconds, 0.5);
            int processorCount = Math.Max(Environment.ProcessorCount, 1);

            var currentCpuMap = new Dictionary<int, TimeSpan>();
            var allProcessInfos = new Dictionary<int, ProcessMetric>();

            // 1. GPU 사용률 수집 (PID별 합산, PDH)
            var gpuByPid = CollectGpuUsageByPid();

            // 2. 전체 프로세스 CPU / 메모리 스냅샷
            Process[] processes;
            try
            {
                processes = Process.GetProcesses();
            }
            catch (Exception ex)
            {
                SimpleLogger.LogError("[ProcessMonitor] 프로세스 목록 조회 실패", ex);
                return result;
            }

            foreach (var proc in processes)
            {
                using (proc)
                {
                    try
                    {
                        int pid = proc.Id;
                        if (pid <= 4) continue; // Idle / System 제외

                        string name = proc.ProcessName;
                        double memMb = Math.Round(proc.WorkingSet64 / (1024.0 * 1024.0), 1);

                        double cpuPercent = 0;
                        try
                        {
                            TimeSpan totalCpu = proc.TotalProcessorTime;
                            currentCpuMap[pid] = totalCpu;

                            if (_prevCpuTimes.TryGetValue(pid, out TimeSpan prevCpu))
                            {
                                double cpuDeltaSec = (totalCpu - prevCpu).TotalSeconds;
                                cpuPercent = Math.Clamp((cpuDeltaSec / (elapsedSeconds * processorCount)) * 100.0, 0.0, 100.0);
                            }
                        }
                        catch
                        {
                            // 권한 부족(보호된 프로세스) 무시
                        }

                        gpuByPid.TryGetValue(pid, out double gpuPercent);

                        allProcessInfos[pid] = new ProcessMetric
                        {
                            Pid = pid,
                            Name = name,
                            CpuPercent = Math.Round(cpuPercent, 1),
                            GpuPercent = Math.Round(Math.Clamp(gpuPercent, 0.0, 100.0), 1),
                            MemoryMb = memMb
                        };
                    }
                    catch
                    {
                        // 프로세스가 조회 도중 종료된 경우 무시
                    }
                }
            }

            _prevCpuTimes.Clear();
            foreach (var kv in currentCpuMap)
            {
                _prevCpuTimes[kv.Key] = kv.Value;
            }
            _prevSampleTime = now;

            // 3. 활성 창(Foreground Window) 프로세스
            var (fgPid, fgTitle) = GetForegroundWindowProcess();
            if (fgPid > 0 && allProcessInfos.TryGetValue(fgPid, out var fgMetric))
            {
                fgMetric.WindowTitle = fgTitle;
            }

            // 4. 항목별 상위 3개 + 활성 창 1개 선정 후 동일 PID 중복 병합
            var merged = new Dictionary<int, ProcessUsageEntry>();

            void AddOrMerge(ProcessMetric? metric, string tag)
            {
                if (metric == null) return;

                if (!merged.TryGetValue(metric.Pid, out var entry))
                {
                    entry = new ProcessUsageEntry
                    {
                        Pid = metric.Pid,
                        Name = metric.Name,
                        WindowTitle = metric.WindowTitle,
                        CpuPercent = metric.CpuPercent,
                        GpuPercent = metric.GpuPercent,
                        MemoryMb = metric.MemoryMb
                    };
                    merged[metric.Pid] = entry;
                }
                else if (string.IsNullOrEmpty(entry.WindowTitle) && !string.IsNullOrEmpty(metric.WindowTitle))
                {
                    entry.WindowTitle = metric.WindowTitle;
                }

                if (!entry.Tags.Contains(tag))
                {
                    entry.Tags.Add(tag);
                }
            }

            var candidateProcesses = allProcessInfos.Values
                .Where(p => !IsIgnoredSystemProcess(NormalizeProcessName(p.Name)))
                .ToList();

            var topCpu = candidateProcesses
                .OrderByDescending(p => p.CpuPercent)
                .Take(TopProcessCount);
            var topGpu = candidateProcesses
                .Where(p => p.GpuPercent > 0)
                .OrderByDescending(p => p.GpuPercent)
                .Take(TopProcessCount);
            var topMem = candidateProcesses
                .OrderByDescending(p => p.MemoryMb)
                .Take(TopProcessCount);
            ProcessMetric? activeMetric = fgPid > 0 && allProcessInfos.TryGetValue(fgPid, out var am) ? am : null;

            AddOrMerge(activeMetric, "Active");
            foreach (var metric in topCpu) AddOrMerge(metric, "CPU");
            foreach (var metric in topGpu) AddOrMerge(metric, "GPU");
            foreach (var metric in topMem) AddOrMerge(metric, "MEM");

            // 5. 게임 프로세스 감지 (전체 실행 프로세스 + 수집된 상위 프로세스)
            List<GameProcessRule> rulesSnapshot;
            lock (_lock)
            {
                rulesSnapshot = _gameRules.ToList();
            }

            var detectedGames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var metric in allProcessInfos.Values)
            {
                var (isGame, matchedName, reason) = EvaluateGame(metric, rulesSnapshot);
                if (!isGame) continue;

                string label = matchedName ?? metric.Name;
                detectedGames.Add(label);

                if (merged.TryGetValue(metric.Pid, out var entry))
                {
                    entry.IsGame = true;
                    entry.MatchedGameName = label;
                    entry.GameReason = reason;
                }
                else if (reason == "list_match")
                {
                    merged[metric.Pid] = new ProcessUsageEntry
                    {
                        Pid = metric.Pid,
                        Name = metric.Name,
                        WindowTitle = metric.WindowTitle,
                        Tags = new List<string> { "Game" },
                        CpuPercent = metric.CpuPercent,
                        GpuPercent = metric.GpuPercent,
                        MemoryMb = metric.MemoryMb,
                        IsGame = true,
                        MatchedGameName = label,
                        GameReason = reason
                    };
                }
            }

            result.ActiveProcess = activeMetric != null && merged.TryGetValue(activeMetric.Pid, out var activeEntry)
                ? activeEntry
                : null;
            result.MergedProcesses = merged.Values.ToList();
            result.DetectedGames = detectedGames.OrderBy(n => n).ToList();
            result.IsGameRunning = result.DetectedGames.Count > 0;
            return result;
        }

        private static (bool IsGame, string? MatchedName, string? Reason) EvaluateGame(
            ProcessMetric metric,
            List<GameProcessRule> rules)
        {
            string normalizedName = NormalizeProcessName(metric.Name);

            foreach (var rule in rules)
            {
                string ruleName = NormalizeProcessName(rule.ProcessName);
                if (string.Equals(normalizedName, ruleName, StringComparison.OrdinalIgnoreCase))
                {
                    string display = string.IsNullOrWhiteSpace(rule.DisplayName) ? rule.ProcessName : rule.DisplayName;
                    return (true, display, "list_match");
                }
            }

            if (IsIgnoredSystemProcess(normalizedName))
            {
                return (false, null, null);
            }

            bool highGpu = metric.GpuPercent >= DefaultHeuristicGpuPercent;
            bool highCpuAndMem = metric.CpuPercent >= DefaultHeuristicCpuPercent && metric.MemoryMb >= DefaultHeuristicMemMb;

            if (highGpu || highCpuAndMem)
            {
                return (true, metric.Name, "high_resource");
            }

            return (false, null, null);
        }

        private static string NormalizeProcessName(string name)
        {
            string trimmed = name.Trim();
            if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                return trimmed[..^4];
            }
            return trimmed;
        }

        private static bool IsIgnoredSystemProcess(string normalizedName)
        {
            return IgnoredProcesses.Contains(normalizedName);
        }

        private static (int Pid, string? Title) GetForegroundWindowProcess()
        {
            try
            {
                IntPtr hWnd = Win32Interop.GetForegroundWindow();
                if (hWnd == IntPtr.Zero) return (0, null);

                Win32Interop.GetWindowThreadProcessId(hWnd, out uint pid);

                var sb = new StringBuilder(256);
                int len = Win32Interop.GetWindowText(hWnd, sb, sb.Capacity);
                string? title = len > 0 ? sb.ToString() : null;

                return ((int)pid, title);
            }
            catch
            {
                return (0, null);
            }
        }

        #region PDH GPU Engine Usage Collection

        private const uint PDH_FMT_DOUBLE = 0x00000200;
        private const uint PDH_MORE_DATA = 0x800007D2;
        private const uint ERROR_SUCCESS = 0;

        [StructLayout(LayoutKind.Sequential)]
        private struct PDH_FMT_COUNTERVALUE
        {
            public uint CStatus;
            public double DoubleValue;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PDH_FMT_COUNTERVALUE_ITEM
        {
            public IntPtr SzName;
            public PDH_FMT_COUNTERVALUE FmtValue;
        }

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        private static extern uint PdhOpenQuery(string? szDataSource, IntPtr dwUserData, out IntPtr phQuery);

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        private static extern uint PdhAddEnglishCounter(IntPtr hQuery, string szFullCounterPath, IntPtr dwUserData, out IntPtr phCounter);

        [DllImport("pdh.dll")]
        private static extern uint PdhCollectQueryData(IntPtr hQuery);

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        private static extern uint PdhGetFormattedCounterArray(
            IntPtr hCounter,
            uint dwFormat,
            ref uint lpdwBufferSize,
            out uint lpdwItemCount,
            IntPtr itemBuffer);

        [DllImport("pdh.dll")]
        private static extern uint PdhCloseQuery(IntPtr hQuery);

        private Dictionary<int, double> CollectGpuUsageByPid()
        {
            var result = new Dictionary<int, double>();
            if (!_gpuPdhSupported) return result;

            try
            {
                if (_pdhQuery == IntPtr.Zero)
                {
                    if (PdhOpenQuery(null, IntPtr.Zero, out _pdhQuery) != ERROR_SUCCESS)
                    {
                        _gpuPdhSupported = false;
                        return result;
                    }

                    const string gpuPath = @"\GPU Engine(*engtype_3D)\Utilization Percentage";
                    if (PdhAddEnglishCounter(_pdhQuery, gpuPath, IntPtr.Zero, out _pdhGpuCounter) != ERROR_SUCCESS)
                    {
                        ClosePdh();
                        _gpuPdhSupported = false;
                        return result;
                    }
                }

                if (PdhCollectQueryData(_pdhQuery) != ERROR_SUCCESS)
                {
                    return result;
                }

                if (!_gpuPdhWarmedUp)
                {
                    _gpuPdhWarmedUp = true;
                    return result;
                }

                uint bufferSize = 0;
                uint itemCount = 0;
                uint status = PdhGetFormattedCounterArray(_pdhGpuCounter, PDH_FMT_DOUBLE, ref bufferSize, out itemCount, IntPtr.Zero);

                if (status != PDH_MORE_DATA || bufferSize == 0)
                {
                    return result;
                }

                IntPtr buffer = Marshal.AllocHGlobal((int)bufferSize);
                try
                {
                    status = PdhGetFormattedCounterArray(_pdhGpuCounter, PDH_FMT_DOUBLE, ref bufferSize, out itemCount, buffer);
                    if (status != ERROR_SUCCESS) return result;

                    int itemSize = Marshal.SizeOf<PDH_FMT_COUNTERVALUE_ITEM>();
                    for (int i = 0; i < itemCount; i++)
                    {
                        IntPtr itemPtr = IntPtr.Add(buffer, i * itemSize);
                        var item = Marshal.PtrToStructure<PDH_FMT_COUNTERVALUE_ITEM>(itemPtr);
                        double value = item.FmtValue.DoubleValue;
                        if (value <= 0 || item.SzName == IntPtr.Zero) continue;

                        string? instanceName = Marshal.PtrToStringUni(item.SzName);
                        if (string.IsNullOrEmpty(instanceName)) continue;

                        var match = GpuPidRegex.Match(instanceName);
                        if (match.Success && int.TryParse(match.Groups[1].Value, out int pid))
                        {
                            result.TryGetValue(pid, out double current);
                            result[pid] = current + value;
                        }
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
            catch (Exception ex)
            {
                SimpleLogger.Log($"[ProcessMonitor] PDH GPU 수집 비활성화: {ex.Message}");
                ClosePdh();
                _gpuPdhSupported = false;
            }

            return result;
        }

        private void ClosePdh()
        {
            if (_pdhQuery != IntPtr.Zero)
            {
                PdhCloseQuery(_pdhQuery);
                _pdhQuery = IntPtr.Zero;
                _pdhGpuCounter = IntPtr.Zero;
            }
        }

        public void Dispose()
        {
            ClosePdh();
        }

        #endregion

        private sealed class ProcessMetric
        {
            public int Pid { get; set; }
            public string Name { get; set; } = string.Empty;
            public string? WindowTitle { get; set; }
            public double CpuPercent { get; set; }
            public double GpuPercent { get; set; }
            public double MemoryMb { get; set; }
        }
    }
}

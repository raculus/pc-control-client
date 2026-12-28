using Microsoft.UI.Xaml;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;
using pc_control_client.Config;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Text.Json;
using System.Threading.Tasks;

namespace pc_control_client.Services
{
    public class StatusMonitorService
    {
        private readonly HttpClient _httpClient;
        private readonly DispatcherTimer _statusTimer = new();
        private readonly DispatcherTimer _heartbeatTimer = new();
        private readonly DispatcherTimer _gameListTimer = new();
        private readonly DispatcherTimer _rediscoverTimer = new();
        private readonly DispatcherTimer _countdownTimer = new();

        private readonly AudioQueuePlayer _audioPlayer = new();
        private readonly ProcessMonitorService _processMonitor = new();
        private ServerDiscoveryService _discoveryService;

        private readonly ClientSettings _settings;
        private readonly HashSet<string> _seenMessageIds = new(StringComparer.Ordinal);
        private readonly RemainingTimeState _timeState = new();
        private bool _hasServerTimeState;
        private bool _hasFreshServerSync;
        private string? _clientName;
        private List<string> _lastDetectedGames = new();
        private int _countdownTickCount;

        private const double ServerSyncUpwardDeadbandSeconds = 15.0;

        private bool _connectionHealthy = true;
        private bool _isDiscovering;
        private DateTimeOffset? _maintenanceExitCooldownUntilUtc;
        private DateTimeOffset? _serverUrlUnlockGraceUntilUtc;
        private DateTimeOffset? _lastAuthErrorNotifiedUtc;
        private int? _lastAuthErrorStatusCode;

        private const int ServerUrlUnlockGraceMinutes = 3;
        private const int DefaultRateLimitCooldownSeconds = 60;
        private const int MaxRateLimitCooldownSeconds = 3600;
        private const int AuthErrorToastCooldownMinutes = 5;

        public string TargetMac { get; private set; }
        public string BaseApiUrl { get; private set; }
        public bool IsPaused { get; private set; }
        public bool IsServerUrlLocked => _settings.ServerUrlLocked;
        public bool IsInitialServerConfigured => _settings.InitialServerConfigured;
        public bool IsConnectionHealthy => _connectionHealthy;
        public bool HasClientApiToken => !string.IsNullOrWhiteSpace(GetClientApiToken());
        public bool HasDiscoveryPublicKey => !string.IsNullOrWhiteSpace(GetExpectedDiscoveryPublicKeyPem());
        public string? PairedPcName => _settings.PairedPcName;
        public string? DiscoveryPublicKeyFingerprint
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(_settings.DiscoveryPublicKeyFingerprint))
                {
                    return _settings.DiscoveryPublicKeyFingerprint;
                }

                string? pem = GetExpectedDiscoveryPublicKeyPem();
                if (!string.IsNullOrWhiteSpace(pem) && Ed25519Verifier.TryParseSpkiPublicKeyPem(pem, out _))
                {
                    return Ed25519Verifier.ComputePublicKeyFingerprint(pem);
                }

                return null;
            }
        }
        public bool IsAdminCredentialStorageActive => ClientSettingsStore.HasAdminCredentialsFile;
        public RemainingTimeState CurrentTimeState => _timeState.Clone();

        public bool Enable60Min { get; set; } = true;
        public bool Enable30Min { get; set; } = true;
        public bool Enable15Min { get; set; } = true;
        public bool Enable10Min { get; set; } = true;
        public bool Enable5Min { get; set; } = true;

        private readonly Dictionary<int, bool> _notifiedMap = new()
        {
            { 3600, false },
            { 1800, false },
            { 900,  false },
            { 600,  false },
            { 300,  false }
        };

        public event Action<ClientStatusResponse>? StatusUpdated;
        public event Action<RemainingTimeState>? TimeStateUpdated;
        public event Action<string>? ServerUrlChanged;
        public event Action<bool>? ServerUrlLockChanged;
        public event Action<bool>? InitialServerConfiguredChanged;
        public event Action<bool>? PauseStateChanged;
        public event Action<int, int>? PauseQuotaChanged;
        public event Action<ChatMessageDto>? ChatMessageReceived;
        public event Action<string, string>? ChatMessageSendFailed;
        public event Action<ProcessSnapshotResult>? TelemetryUpdated;
        public event Action? MaintenanceExitAuthorized;
        public event Action? PairingSucceeded;
        public event Action? PairingReset;
        public event Action<bool>? ConnectionHealthChanged;

        public StatusMonitorService(ClientSettings settings, HttpMessageHandler? httpHandler = null)
        {
            _settings = settings;
            _httpClient = httpHandler != null
                ? new HttpClient(httpHandler) { Timeout = TimeSpan.FromSeconds(5) }
                : new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            TargetMac = GetLocalMacAddress();
            BaseApiUrl = (_settings.LastDiscoveredUrl ?? _settings.BaseApiUrl).TrimEnd('/');

            Enable30Min = _settings.Enable30Min;
            Enable15Min = _settings.Enable15Min;
            Enable10Min = _settings.Enable10Min;
            Enable5Min = _settings.Enable5Min;
            _audioPlayer.SetVolume(_settings.VolumePercent);

            _discoveryService = new ServerDiscoveryService(_settings.DiscoveryUdpPort);

            _statusTimer.Interval = TimeSpan.FromSeconds(30);
            _statusTimer.Tick += async (s, e) => await FetchStatusAsync();

            int hbInterval = Math.Clamp(_settings.HeartbeatIntervalSeconds, 10, 30);
            _heartbeatTimer.Interval = TimeSpan.FromSeconds(hbInterval);
            _heartbeatTimer.Tick += async (s, e) => await SendHeartbeatAsync();

            _gameListTimer.Interval = TimeSpan.FromMinutes(10);
            _gameListTimer.Tick += async (s, e) => await FetchGameListAsync();

            _rediscoverTimer.Interval = TimeSpan.FromSeconds(60);
            _rediscoverTimer.Tick += async (s, e) =>
            {
                if (!_connectionHealthy)
                {
                    await TryDiscoverServerAsync();
                }
            };

            _countdownTimer.Interval = TimeSpan.FromSeconds(1);
            _countdownTimer.Tick += (s, e) => OnCountdownTick();
        }

        public void Start()
        {
            // 강제종료 후 재시작 시 UI가 비게임/0분으로 깜박이지 않도록 직전 상태를 먼저 복원
            RestoreLastState();

            _statusTimer.Start();
            _heartbeatTimer.Start();
            _gameListTimer.Start();
            _rediscoverTimer.Start();
            _countdownTimer.Start();

            _ = InitializeAsync();
        }

        public void Stop()
        {
            _statusTimer.Stop();
            _heartbeatTimer.Stop();
            _gameListTimer.Stop();
            _rediscoverTimer.Stop();
            _countdownTimer.Stop();
        }

        private async Task InitializeAsync()
        {
            // 시작 시 자동 탐색 시도 (실패 시 캐싱된 주소 사용)
            await TryDiscoverServerAsync();
            await FetchGameListAsync();
            // 현재 실행 중인 게임 상태를 먼저 서버에 보고한 뒤 최신 상태로 보정 (게임중→비게임→게임중 깜박임 방지)
            await SendHeartbeatAsync();
            await FetchStatusAsync();
            await FetchDiscoveryPublicKeyAsync();
            await PollMessagesAsync();
        }

        public string? GetClientApiToken()
        {
            string? envToken = Environment.GetEnvironmentVariable("CLIENT_API_TOKEN");
            if (!string.IsNullOrWhiteSpace(envToken))
            {
                return envToken.Trim();
            }

            return !string.IsNullOrWhiteSpace(_settings.ClientApiToken)
                ? _settings.ClientApiToken.Trim()
                : null;
        }

        public string? GetExpectedDiscoveryPublicKeyPem()
        {
            string? envKey = Environment.GetEnvironmentVariable("DISCOVERY_PUBLIC_KEY");
            if (string.IsNullOrWhiteSpace(envKey))
            {
                envKey = Environment.GetEnvironmentVariable("DISCOVERY_PUBLIC_KEY_PEM");
            }

            if (!string.IsNullOrWhiteSpace(envKey))
            {
                return envKey.Trim().Replace("\\n", "\n");
            }

            return !string.IsNullOrWhiteSpace(_settings.DiscoveryPublicKeyPem)
                ? _settings.DiscoveryPublicKeyPem.Trim()
                : null;
        }

        private string? GetExpectedDiscoverySecret()
        {
            string? envSecret = Environment.GetEnvironmentVariable("DISCOVERY_SECRET");
            if (!string.IsNullOrWhiteSpace(envSecret))
            {
                return envSecret.Trim();
            }

            return !string.IsNullOrWhiteSpace(_settings.DiscoverySecret)
                ? _settings.DiscoverySecret.Trim()
                : null;
        }

        private HttpRequestMessage CreateClientRequest(HttpMethod method, string url, HttpContent? content = null)
        {
            var request = new HttpRequestMessage(method, url);
            if (content != null)
            {
                request.Content = content;
            }

            string? clientApiToken = GetClientApiToken();
            if (!string.IsNullOrWhiteSpace(clientApiToken))
            {
                request.Headers.TryAddWithoutValidation("x-client-token", clientApiToken);
            }

            return request;
        }

        private void HandleAuthErrorResponse(string context, HttpStatusCode statusCode)
        {
            int code = (int)statusCode;
            if (statusCode != HttpStatusCode.Unauthorized && statusCode != HttpStatusCode.Forbidden)
            {
                return;
            }

            string detail = statusCode == HttpStatusCode.Unauthorized
                ? "CLIENT_API_TOKEN 미설정 또는 불일치 (HTTP 401)"
                : $"토큰과 MAC 주소({TargetMac}) 불일치 또는 접근 거부 (HTTP 403)";

            SimpleLogger.LogError($"[Auth] {context} 인증 실패: {detail}");

            DateTimeOffset now = DateTimeOffset.UtcNow;
            bool shouldNotify =
                !_lastAuthErrorNotifiedUtc.HasValue ||
                _lastAuthErrorStatusCode != code ||
                (now - _lastAuthErrorNotifiedUtc.Value).TotalMinutes >= AuthErrorToastCooldownMinutes;

            if (shouldNotify)
            {
                _lastAuthErrorNotifiedUtc = now;
                _lastAuthErrorStatusCode = code;
                ShowToastNotification(
                    "서버 인증 오류",
                    statusCode == HttpStatusCode.Unauthorized
                        ? "클라이언트 API 토큰이 설정되지 않았거나 일치하지 않습니다. 설정에서 토큰을 확인하세요."
                        : "API 토큰과 현재 PC의 MAC 주소가 일치하지 않습니다.");
            }
        }

        public void ClearAuthErrorNoticeState()
        {
            _lastAuthErrorNotifiedUtc = null;
            _lastAuthErrorStatusCode = null;
        }

        public void UpdateSecuritySettings(string? clientApiToken, string? discoveryPublicKeyPem)
        {
            bool changed = false;

            string? normalizedToken = string.IsNullOrWhiteSpace(clientApiToken) ? null : clientApiToken.Trim();
            if (!string.Equals(_settings.ClientApiToken, normalizedToken, StringComparison.Ordinal))
            {
                _settings.ClientApiToken = normalizedToken;
                changed = true;
            }

            string? normalizedKey = string.IsNullOrWhiteSpace(discoveryPublicKeyPem)
                ? null
                : discoveryPublicKeyPem.Trim().Replace("\\n", "\n");
            if (!string.Equals(_settings.DiscoveryPublicKeyPem, normalizedKey, StringComparison.Ordinal))
            {
                _settings.DiscoveryPublicKeyPem = normalizedKey;
                changed = true;
            }

            if (changed)
            {
                ClientSettingsStore.Save(_settings);
                ClearAuthErrorNoticeState();
                SimpleLogger.Log("[Security] 클라이언트 API 토큰/Ed25519 공개키 설정이 업데이트되었습니다.");
            }
        }

        /// <summary>
        /// 6자리 OTP 코드로 서버에 1회 자동 연동(POST /api/client/pair)을 요청합니다.
        /// 성공 시 발급된 api_token과 public_key를 관리자 전용 경로 + Windows DPAPI(LocalMachine)로 저장하고
        /// UDP 자동 탐색 응답 서명 검증(핀닝)에 사용합니다.
        /// </summary>
        public async Task<PairResult> PairWithOtpAsync(string serverUrl, string otpCode)
        {
            string normalizedUrl = (serverUrl ?? string.Empty).Trim().TrimEnd('/');
            if (!ServerDiscoveryService.IsValidHttpUrl(normalizedUrl))
            {
                return new PairResult
                {
                    Ok = false,
                    Message = "올바른 http:// 또는 https:// 서버 주소를 입력해 주세요."
                };
            }

            string code = (otpCode ?? string.Empty).Trim();
            if (code.Length != 6 || !code.All(char.IsDigit))
            {
                return new PairResult
                {
                    Ok = false,
                    Message = "6자리 숫자 OTP 코드를 입력해 주세요."
                };
            }

            string pairUrl = $"{normalizedUrl}/api/client/pair";
            try
            {
                var payload = new PairRequest
                {
                    MacAddress = TargetMac,
                    Code = code
                };

                using var request = new HttpRequestMessage(HttpMethod.Post, pairUrl)
                {
                    Content = JsonContent.Create(payload, AppJsonContext.Default.PairRequest)
                };

                using var response = await _httpClient.SendAsync(request);
                PairResponse? data = null;
                try
                {
                    data = await response.Content.ReadFromJsonAsync(AppJsonContext.Default.PairResponse);
                }
                catch
                {
                    // 비JSON 응답은 아래 기본 메시지로 처리
                }

                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    int retryAfterSeconds = ParseRetryAfterSeconds(response);
                    SimpleLogger.Log($"[Pair] 서버 요청 제한 (HTTP 429, Retry-After={retryAfterSeconds}s)");
                    return new PairResult
                    {
                        Ok = false,
                        StatusCode = (int)HttpStatusCode.TooManyRequests,
                        RetryAfterSeconds = retryAfterSeconds,
                        Message = !string.IsNullOrWhiteSpace(data?.Message)
                            ? data.Message
                            : $"시도 횟수가 초과되었습니다. {retryAfterSeconds}초 후에 다시 시도하세요."
                    };
                }

                if (!response.IsSuccessStatusCode)
                {
                    int statusCode = (int)response.StatusCode;
                    SimpleLogger.Log($"[Pair] 페어링 실패 (HTTP {statusCode})");
                    string defaultMsg = response.StatusCode switch
                    {
                        HttpStatusCode.Unauthorized => "OTP 코드가 올바르지 않거나 만료되었습니다. (HTTP 401)",
                        HttpStatusCode.Forbidden => "페어링이 거부되었습니다. 이미 사용된 OTP이거나 MAC 주소가 등록되지 않았습니다. (HTTP 403)",
                        HttpStatusCode.NotFound => "서버에서 페어링 엔드포인트를 찾지 못했습니다. (HTTP 404)",
                        _ => $"페어링에 실패했습니다. (HTTP {statusCode})"
                    };
                    return new PairResult
                    {
                        Ok = false,
                        StatusCode = statusCode,
                        Message = !string.IsNullOrWhiteSpace(data?.Message) ? data.Message : defaultMsg
                    };
                }

                if (data == null || !data.Ok || string.IsNullOrWhiteSpace(data.ApiToken))
                {
                    SimpleLogger.Log("[Pair] 페어링 응답이 유효하지 않습니다 (ok=false 또는 api_token 누락).");
                    return new PairResult
                    {
                        Ok = false,
                        StatusCode = (int)response.StatusCode,
                        Message = !string.IsNullOrWhiteSpace(data?.Message)
                            ? data.Message
                            : "서버 응답에 유효한 api_token이 없습니다."
                    };
                }

                // 공개키(Ed25519 SPKI PEM) 및 fingerprint 검증
                string? publicKeyPem = string.IsNullOrWhiteSpace(data.PublicKey)
                    ? null
                    : data.PublicKey.Trim().Replace("\\n", "\n");
                string? computedFingerprint = null;

                if (!string.IsNullOrWhiteSpace(publicKeyPem))
                {
                    if (!Ed25519Verifier.TryParseSpkiPublicKeyPem(publicKeyPem, out _))
                    {
                        SimpleLogger.LogError("[Pair] 페어링 응답의 public_key PEM 형식이 올바르지 않습니다.");
                        return new PairResult
                        {
                            Ok = false,
                            StatusCode = (int)response.StatusCode,
                            Message = "서버가 반환한 공개키(Ed25519 PEM) 형식이 올바르지 않습니다."
                        };
                    }

                    computedFingerprint = Ed25519Verifier.ComputePublicKeyFingerprint(publicKeyPem);
                    if (!string.IsNullOrWhiteSpace(data.PublicKeyFingerprint) &&
                        !TotpService.FixedTimeEquals(data.PublicKeyFingerprint.Trim().ToLowerInvariant(), computedFingerprint))
                    {
                        SimpleLogger.LogError($"[Pair] 공개키 fingerprint 불일치 (응답: {data.PublicKeyFingerprint}, 계산: {computedFingerprint})");
                        return new PairResult
                        {
                            Ok = false,
                            StatusCode = (int)response.StatusCode,
                            Message = "서버 공개키 fingerprint 검증에 실패했습니다."
                        };
                    }
                }

                string apiToken = data.ApiToken.Trim();
                string? fingerprint = computedFingerprint ?? data.PublicKeyFingerprint?.Trim();

                // 관리자 전용 경로 + Windows DPAPI(LocalMachine)로 저장 시도
                var creds = new SecureClientCredentials
                {
                    ApiToken = apiToken,
                    PcId = data.PcId,
                    PcName = data.PcName?.Trim(),
                    ServerId = data.ServerId?.Trim(),
                    Algorithm = string.IsNullOrWhiteSpace(data.Algorithm) ? "ed25519" : data.Algorithm.Trim(),
                    PublicKey = publicKeyPem,
                    PublicKeyFingerprint = fingerprint,
                    PairedAtUtc = DateTimeOffset.UtcNow
                };

                bool storedInAdminPath = ClientSettingsStore.SaveSecureCredentials(creds);
                if (!storedInAdminPath)
                {
                    SimpleLogger.Log("[Pair] 관리자 전용 경로 저장에 실패하여 DPAPI(CurrentUser) 로컬 저장소로 폴백합니다.");
                }

                // 메모리 설정 및 서버 URL 반영
                BaseApiUrl = normalizedUrl;
                _settings.BaseApiUrl = normalizedUrl;
                _settings.LastDiscoveredUrl = normalizedUrl;
                _settings.ClientApiToken = apiToken;
                _settings.PairedPcId = data.PcId;
                _settings.PairedPcName = data.PcName?.Trim();
                if (!string.IsNullOrWhiteSpace(data.ServerId))
                {
                    _settings.TrustedServerId = data.ServerId.Trim();
                }
                if (!string.IsNullOrWhiteSpace(publicKeyPem))
                {
                    _settings.DiscoveryPublicKeyPem = publicKeyPem;
                    _settings.DiscoveryPublicKeyFingerprint = fingerprint;
                }

                _serverUrlUnlockGraceUntilUtc = null;
                ClientSettingsStore.Save(_settings);
                ClearAuthErrorNoticeState();

                // 최초 설정 완료 처리 + 보호 기능 활성화 + URL 잠금
                LockServerUrlIfNeeded(data.ServerId, null);

                ServerUrlChanged?.Invoke(BaseApiUrl);
                PairingSucceeded?.Invoke();

                SimpleLogger.Log($"[Pair] 서버 자동 연동 완료 (pc_id={data.PcId}, pc_name={data.PcName}, server_id={data.ServerId}, fp={fingerprint}, adminStore={storedInAdminPath})");

                // 연동 직후 즉시 최신 데이터 동기화
                _ = FetchGameListAsync();
                _ = SendHeartbeatAsync();
                _ = FetchStatusAsync();
                _ = PollMessagesAsync();

                return new PairResult
                {
                    Ok = true,
                    StatusCode = (int)response.StatusCode,
                    PcId = data.PcId,
                    PcName = data.PcName?.Trim(),
                    ServerId = data.ServerId?.Trim(),
                    PublicKeyFingerprint = fingerprint,
                    StoredInAdminPath = storedInAdminPath,
                    Message = storedInAdminPath
                        ? "서버 연동이 완료되었습니다. (관리자 전용 DPAPI 저장소에 보관됨)"
                        : "서버 연동이 완료되었습니다. (비관리자 실행: DPAPI CurrentUser로 폴백 저장됨)"
                };
            }
            catch (Exception ex)
            {
                SimpleLogger.LogError($"[Pair] 페어링 요청 중 예외 발생 ({pairUrl})", ex);
                return new PairResult
                {
                    Ok = false,
                    Message = "서버와 통신하지 못했습니다. 서버 주소와 네트워크 연결을 확인하세요."
                };
            }
        }

        public TimeSpan GetMaintenanceExitCooldownRemaining()
        {
            if (!_maintenanceExitCooldownUntilUtc.HasValue)
            {
                return TimeSpan.Zero;
            }

            TimeSpan remaining = _maintenanceExitCooldownUntilUtc.Value - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                _maintenanceExitCooldownUntilUtc = null;
                return TimeSpan.Zero;
            }

            return remaining;
        }

        public async Task<bool> TryDiscoverServerAsync(bool forceUnverified = false)
        {
            if (_isDiscovering) return false;
            _isDiscovering = true;

            try
            {
                bool requireTrusted = IsServerUrlLocked && !forceUnverified;
                var found = await _discoveryService.DiscoverServerAsync(
                    TargetMac,
                    cachedUrl: _settings.LastDiscoveredUrl ?? _settings.BaseApiUrl,
                    timeoutMs: 2500,
                    requireTrustedServer: requireTrusted,
                    expectedServerId: _settings.TrustedServerId,
                    expectedPublicKeyPem: GetExpectedDiscoveryPublicKeyPem(),
                    expectedDiscoverySecret: GetExpectedDiscoverySecret()
                );

                if (found != null && ServerDiscoveryService.IsValidHttpUrl(found.Url))
                {
                    string normalized = found.Url.TrimEnd('/');
                    bool urlChanged = !string.Equals(BaseApiUrl, normalized, StringComparison.OrdinalIgnoreCase);

                    // 잠금 상태에서 검증되지 않은 폴백 URL로 덮어쓰기 방지
                    if (requireTrusted && !found.Verified && urlChanged)
                    {
                        SimpleLogger.Log($"[Discovery] 잠금 상태에서 미검증 URL 변경 차단: {normalized}");
                        return false;
                    }

                    BaseApiUrl = normalized;
                    _settings.LastDiscoveredUrl = BaseApiUrl;
                    if (!string.IsNullOrWhiteSpace(found.ServerId) && string.IsNullOrWhiteSpace(_settings.TrustedServerId))
                    {
                        _settings.TrustedServerId = found.ServerId;
                    }
                    ClientSettingsStore.Save(_settings);
                    ServerUrlChanged?.Invoke(BaseApiUrl);
                    return true;
                }
            }
            finally
            {
                _isDiscovering = false;
            }

            return false;
        }

        public bool UpdateBaseApiUrl(string newBaseUrl, bool bypassLock = false)
        {
            if (IsServerUrlLocked && !bypassLock)
            {
                SimpleLogger.Log("[ServerLock] 서버 주소가 잠금 상태여서 변경이 거부되었습니다.");
                return false;
            }

            if (!ServerDiscoveryService.IsValidHttpUrl(newBaseUrl))
            {
                SimpleLogger.Log($"[ServerLock] 유효하지 않은 서버 URL 형식 거부: {newBaseUrl}");
                return false;
            }

            BaseApiUrl = newBaseUrl.Trim().TrimEnd('/');
            _settings.BaseApiUrl = BaseApiUrl;
            _settings.LastDiscoveredUrl = BaseApiUrl;
            if (bypassLock)
            {
                // 관리자가 인증 후 수동으로 서버 주소를 변경하면 기존 신뢰 서버 ID 초기화 후 재잠금 대기
                _settings.TrustedServerId = null;
                _settings.ServerUrlLocked = false;
                ServerUrlLockChanged?.Invoke(false);
            }
            // 사용자가 새 주소를 저장했으므로 수동 해제 유예를 종료하고, 새 서버 연결 성공 시 재잠금되도록 함
            _serverUrlUnlockGraceUntilUtc = null;
            ClientSettingsStore.Save(_settings);
            ServerUrlChanged?.Invoke(BaseApiUrl);

            _ = FetchGameListAsync();
            _ = FetchStatusAsync();
            _ = SendHeartbeatAsync();
            return true;
        }

        private void SetConnectionHealthy(bool healthy)
        {
            if (_connectionHealthy == healthy)
            {
                return;
            }

            _connectionHealthy = healthy;
            ConnectionHealthChanged?.Invoke(healthy);
        }

        /// <summary>
        /// 현재 설정된 서버와 실제로 HTTP 통신이 가능한지 짧게 확인합니다.
        /// 타임아웃/네트워크 오류/502·503·504 등 연결 불가 상태만 false를 반환하며,
        /// 그 외 HTTP 응답(2xx, 401, 403, 500 등)이 도착하면 서버가 응답 중이므로 true를 반환합니다.
        /// </summary>
        public async Task<bool> CheckServerReachabilityAsync(int timeoutMs = 2500)
        {
            if (!ServerDiscoveryService.IsValidHttpUrl(BaseApiUrl))
            {
                SetConnectionHealthy(false);
                return false;
            }

            try
            {
                string fullUrl = $"{BaseApiUrl}/api/client/status-by-mac?mac={Uri.EscapeDataString(TargetMac)}";
                using var cts = new System.Threading.CancellationTokenSource(timeoutMs);
                using var request = CreateClientRequest(HttpMethod.Get, fullUrl);
                using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);

                bool unreachableStatus =
                    response.StatusCode == HttpStatusCode.BadGateway ||
                    response.StatusCode == HttpStatusCode.ServiceUnavailable ||
                    response.StatusCode == HttpStatusCode.GatewayTimeout;

                if (unreachableStatus)
                {
                    SetConnectionHealthy(false);
                    return false;
                }

                // 정상 응답(2xx)뿐 아니라 401/403 등도 서버 프로세스가 살아 응답 중이므로 통신 가능으로 판단
                if (response.IsSuccessStatusCode)
                {
                    SetConnectionHealthy(true);
                }
                return true;
            }
            catch (Exception ex)
            {
                SimpleLogger.Log($"[PairingReset] 서버 연결 확인 실패(오프라인으로 판단): {ex.Message}");
                SetConnectionHealthy(false);
                return false;
            }
        }

        /// <summary>
        /// 서버와 통신이 불가능할 때만 연동을 초기화합니다.
        /// 관리자 전용 자격 증명 삭제 가능 여부와 함께 성공 여부를 반환합니다.
        /// </summary>
        public async Task<(bool Ok, string Message, bool AdminCredentialsCleared)> ResetPairingWhenOfflineAsync()
        {
            bool reachable = await CheckServerReachabilityAsync();
            if (reachable)
            {
                SimpleLogger.Log("[PairingReset] 서버와 통신 가능 상태여서 연동 초기화가 거부되었습니다.");
                return (
                    false,
                    "서버와 통신이 가능하여 연동을 초기화할 수 없습니다. 서버에서 OTP를 발급받아 잠금 해제를 이용하세요.",
                    false
                );
            }

            bool adminCleared = ClientSettingsStore.DeleteSecureCredentials();

            _settings.ServerUrlLocked = false;
            _settings.InitialServerConfigured = false;
            _settings.TrustedServerId = null;
            _settings.ClientApiToken = null;
            _settings.DiscoveryPublicKeyPem = null;
            _settings.DiscoveryPublicKeyFingerprint = null;
            _settings.DiscoverySecret = null;
            _settings.PairedPcId = null;
            _settings.PairedPcName = null;
            _settings.LastDiscoveredUrl = null;
            _settings.LastMessageId = 0;
            _serverUrlUnlockGraceUntilUtc = null;

            ClientSettingsStore.Save(_settings);
            ClientSettingsStore.DeleteLastState();

            _seenMessageIds.Clear();
            _hasServerTimeState = false;
            _hasFreshServerSync = false;
            _clientName = null;
            _lastDetectedGames.Clear();
            _countdownTickCount = 0;
            IsPaused = false;
            _timeState.IsPaused = false;
            _timeState.HasServerPauseState = false;
            _timeState.ShouldShutdown = false;
            _timeState.EffectiveRemainingSeconds = 0;
            _timeState.NominalRemainingSeconds = 0;
            _timeState.ClientName = null;
            _timeState.LastBootedAt = null;
            _timeState.PauseElapsedSeconds = 0;
            _timeState.PauseStartedAt = null;
            _timeState.PauseStartedAtMs = null;
            _timeState.PauseRemainingCount = 0;
            _timeState.DailyPauseCount = 0;

            ClearAuthErrorNoticeState();

            foreach (var key in _notifiedMap.Keys.ToList())
            {
                _notifiedMap[key] = false;
            }

            SimpleLogger.Log($"[PairingReset] 오프라인 상태에서 연동 초기화 완료 (adminCleared={adminCleared})");

            ServerUrlLockChanged?.Invoke(false);
            InitialServerConfiguredChanged?.Invoke(false);
            PauseStateChanged?.Invoke(false);
            TimeStateUpdated?.Invoke(_timeState.Clone());
            PairingReset?.Invoke();

            string msg = adminCleared
                ? "연동이 초기화되었습니다. 새 서버 주소와 관리자 OTP로 다시 연동하세요."
                : "로컬 연동은 초기화되었으나 관리자 전용 자격 증명 파일 삭제 권한이 없습니다. 관리자 권한으로 재실행해 다시 초기화하세요.";

            return (true, msg, adminCleared);
        }

        public void UnlockServerUrl()
        {
            _serverUrlUnlockGraceUntilUtc = DateTimeOffset.UtcNow.AddMinutes(ServerUrlUnlockGraceMinutes);
            bool wasLocked = _settings.ServerUrlLocked;
            _settings.ServerUrlLocked = false;
            if (wasLocked)
            {
                ClientSettingsStore.Save(_settings);
                ServerUrlLockChanged?.Invoke(false);
            }
            SimpleLogger.Log($"[ServerLock] 유지보수 인증으로 서버 주소 잠금이 해제되었습니다. ({ServerUrlUnlockGraceMinutes}분간 자동 재잠금 유예)");
        }

        private void LockServerUrlIfNeeded(string? serverId = null, string? discoverySecret = null)
        {
            bool changed = false;
            bool lockChanged = false;
            bool initialConfiguredChanged = false;

            if (!_settings.InitialServerConfigured)
            {
                _settings.InitialServerConfigured = true;
                changed = true;
                initialConfiguredChanged = true;
                SimpleLogger.Log($"[InitialSetup] 최초 서버 연결 완료 - 보호 기능 활성화 대상: {BaseApiUrl}");
            }

            bool inUnlockGrace = _serverUrlUnlockGraceUntilUtc.HasValue &&
                                 DateTimeOffset.UtcNow < _serverUrlUnlockGraceUntilUtc.Value;

            if (!inUnlockGrace)
            {
                _serverUrlUnlockGraceUntilUtc = null;
                if (!_settings.ServerUrlLocked)
                {
                    _settings.ServerUrlLocked = true;
                    changed = true;
                    lockChanged = true;
                    SimpleLogger.Log($"[ServerLock] 서버 연결 성공으로 주소 잠금 활성화: {BaseApiUrl}");
                }
            }

            if (!string.IsNullOrWhiteSpace(serverId) && !string.Equals(_settings.TrustedServerId, serverId, StringComparison.Ordinal))
            {
                _settings.TrustedServerId = serverId.Trim();
                changed = true;
            }

            if (!string.IsNullOrWhiteSpace(discoverySecret) && !string.Equals(_settings.DiscoverySecret, discoverySecret, StringComparison.Ordinal))
            {
                _settings.DiscoverySecret = discoverySecret.Trim();
                changed = true;
            }

            if (changed)
            {
                ClientSettingsStore.Save(_settings);
                if (initialConfiguredChanged)
                {
                    InitialServerConfiguredChanged?.Invoke(true);
                }
                if (lockChanged)
                {
                    ServerUrlLockChanged?.Invoke(_settings.ServerUrlLocked);
                }
            }
        }

        public void SaveAlertSettings()
        {
            _settings.Enable30Min = Enable30Min;
            _settings.Enable15Min = Enable15Min;
            _settings.Enable10Min = Enable10Min;
            _settings.Enable5Min = Enable5Min;
            ClientSettingsStore.Save(_settings);
        }

        public void SetVolume(int volumePercent)
        {
            _audioPlayer.SetVolume(volumePercent);
            _settings.VolumePercent = volumePercent;
            ClientSettingsStore.Save(_settings);
        }

        public async Task FetchStatusAsync()
        {
            try
            {
                string fullUrl = $"{BaseApiUrl}/api/client/status-by-mac?mac={Uri.EscapeDataString(TargetMac)}";
                SimpleLogger.Log($"Fetching status from: {fullUrl}");

                using var request = CreateClientRequest(HttpMethod.Get, fullUrl);
                using var response = await _httpClient.SendAsync(request);

                if (response.StatusCode == HttpStatusCode.Unauthorized || response.StatusCode == HttpStatusCode.Forbidden)
                {
                    SetConnectionHealthy(false);
                    HandleAuthErrorResponse("status-by-mac", response.StatusCode);
                    return;
                }

                if (!response.IsSuccessStatusCode)
                {
                    SetConnectionHealthy(false);
                    SimpleLogger.LogError($"상태 조회 실패 (HTTP {(int)response.StatusCode})");
                    return;
                }

                var data = await response.Content.ReadFromJsonAsync(
                    AppJsonContext.Default.ClientStatusResponse
                );

                if (data == null) return;

                SetConnectionHealthy(true);
                LockServerUrlIfNeeded(data.ServerId, data.DiscoverySecret);
                if (!string.IsNullOrWhiteSpace(data.Name))
                {
                    _clientName = data.Name.Trim();
                }

                bool pauseChanged = ApplyPauseStateFromServer(
                    isPaused: data.EffectiveIsPaused,
                    pauseRemainingCount: data.PauseRemainingCount,
                    dailyPauseCount: data.DailyPauseCount,
                    pauseElapsedSeconds: data.PauseElapsedSeconds,
                    pauseStartedAt: data.PauseStartedAt,
                    pauseStartedAtMs: data.PauseStartedAtMs,
                    pauseAlertSeconds: data.PauseAlertSeconds,
                    pauseAlertSent: data.PauseAlertSent,
                    source: "status-by-mac");

                ApplyServerTimeState(
                    effectiveSeconds: data.ResolvedEffectiveRemainingSeconds,
                    nominalSeconds: data.ResolvedNominalRemainingSeconds,
                    deductionMultiplier: data.DeductionMultiplier,
                    timeMultiplier: data.TimeMultiplier,
                    activityMultiplier: data.ActivityMultiplier,
                    isGaming: data.ResolvedIsGaming,
                    isPaused: data.EffectiveIsPaused,
                    shouldShutdown: data.ShouldShutdown,
                    clientName: data.Name,
                    lastBootedAt: data.LastBootedAt,
                    forceTimeSync: pauseChanged
                );

                StatusUpdated?.Invoke(data);
                CheckAndNotify(_timeState.DisplayEffectiveSeconds);
            }
            catch (Exception ex)
            {
                SetConnectionHealthy(false);
                SimpleLogger.LogError("상태 조회 실패", ex);
            }
        }

        /// <summary>
        /// GET /api/client/discovery-key 엔드포인트에서 서버 Ed25519 공개키(SPKI PEM)를 조회하여
        /// 로컬에 공개키가 아직 설정되지 않았을 때 고정(pinning)합니다.
        /// 이미 공개키가 설정된 경우에는 덮어쓰지 않고 일치 여부만 검증 로그로 남깁니다.
        /// </summary>
        public async Task<bool> FetchDiscoveryPublicKeyAsync()
        {
            try
            {
                string url = $"{BaseApiUrl}/api/client/discovery-key";
                using var request = CreateClientRequest(HttpMethod.Get, url);
                using var response = await _httpClient.SendAsync(request);

                if (response.StatusCode == HttpStatusCode.Unauthorized || response.StatusCode == HttpStatusCode.Forbidden)
                {
                    HandleAuthErrorResponse("discovery-key", response.StatusCode);
                    return false;
                }

                if (!response.IsSuccessStatusCode)
                {
                    SimpleLogger.Log($"[DiscoveryKey] 공개키 조회 실패 (HTTP {(int)response.StatusCode})");
                    return false;
                }

                var data = await response.Content.ReadFromJsonAsync(AppJsonContext.Default.DiscoveryKeyResponse);
                string? pem = data?.ResolvedPublicKeyPem?.Trim();
                if (string.IsNullOrWhiteSpace(pem))
                {
                    SimpleLogger.Log("[DiscoveryKey] 응답에 유효한 공개키 PEM이 없습니다.");
                    return false;
                }

                if (!Ed25519Verifier.TryParseSpkiPublicKeyPem(pem, out _))
                {
                    SimpleLogger.LogError("[DiscoveryKey] 응답의 공개키 PEM 형식이 올바르지 않습니다 (SPKI Ed25519 필요).");
                    return false;
                }

                string fetchedFingerprint = Ed25519Verifier.ComputePublicKeyFingerprint(pem);
                if (!string.IsNullOrWhiteSpace(data?.ResolvedFingerprint) &&
                    !TotpService.FixedTimeEquals(data.ResolvedFingerprint.Trim().ToLowerInvariant(), fetchedFingerprint))
                {
                    SimpleLogger.LogError($"[DiscoveryKey] 공개키 fingerprint 불일치 (응답: {data.ResolvedFingerprint}, 계산: {fetchedFingerprint})");
                    return false;
                }

                string? existingPem = GetExpectedDiscoveryPublicKeyPem();
                if (!string.IsNullOrWhiteSpace(existingPem))
                {
                    string existingFingerprint = Ed25519Verifier.ComputePublicKeyFingerprint(existingPem);
                    if (!TotpService.FixedTimeEquals(existingFingerprint, fetchedFingerprint))
                    {
                        SimpleLogger.LogError($"[DiscoveryKey] 서버 공개키가 로컬 고정(pinned) 공개키와 다릅니다! (로컬: {existingFingerprint}, 서버: {fetchedFingerprint})");
                        return false;
                    }

                    return true;
                }

                _settings.DiscoveryPublicKeyPem = pem;
                if (!string.IsNullOrWhiteSpace(data?.ServerId) && string.IsNullOrWhiteSpace(_settings.TrustedServerId))
                {
                    _settings.TrustedServerId = data.ServerId.Trim();
                }

                ClientSettingsStore.Save(_settings);
                SimpleLogger.Log($"[DiscoveryKey] 서버 Ed25519 공개키를 고정(pinning)했습니다 (fingerprint={fetchedFingerprint}).");
                return true;
            }
            catch (Exception ex)
            {
                SimpleLogger.LogError("[DiscoveryKey] 공개키 조회 중 예외 발생", ex);
                return false;
            }
        }

        public async Task FetchGameListAsync()
        {
            try
            {
                string url = $"{BaseApiUrl}/api/client/games";
                using var request = CreateClientRequest(HttpMethod.Get, url);
                using var response = await _httpClient.SendAsync(request);

                if (response.StatusCode == HttpStatusCode.Unauthorized || response.StatusCode == HttpStatusCode.Forbidden)
                {
                    HandleAuthErrorResponse("games", response.StatusCode);
                    return;
                }

                if (!response.IsSuccessStatusCode)
                {
                    SimpleLogger.Log($"[GameList] 게임 목록 조회 실패 (HTTP {(int)response.StatusCode}, 기존 캐시 유지)");
                    return;
                }

                string json = await response.Content.ReadAsStringAsync();

                // 1) { "games": [ { "process_name": "..." } ] } 형태
                var wrapped = JsonSerializer.Deserialize(json, AppJsonContext.Default.GameListResponse);
                if (wrapped?.Games != null && wrapped.Games.Count > 0)
                {
                    _processMonitor.UpdateGameRules(wrapped.Games);
                    SimpleLogger.Log($"[GameList] 서버 게임 목록 수신: {wrapped.Games.Count}개");
                    return;
                }

                // 2) ["LeagueClient", "VALORANT", ...] 단순 배열 폴백
                var simpleList = JsonSerializer.Deserialize(json, AppJsonContext.Default.ListString);
                if (simpleList != null && simpleList.Count > 0)
                {
                    _processMonitor.UpdateGameRules(
                        simpleList.Select(name => new GameProcessRule { ProcessName = name, DisplayName = name })
                    );
                    SimpleLogger.Log($"[GameList] 서버 게임 목록(배열) 수신: {simpleList.Count}개");
                }
            }
            catch (Exception ex)
            {
                SimpleLogger.Log($"[GameList] 게임 목록 조회 실패 (기존 캐시 유지): {ex.Message}");
            }
        }

        private bool ApplyPauseStateFromServer(
            bool? isPaused,
            int? pauseRemainingCount,
            int? dailyPauseCount,
            int? pauseElapsedSeconds,
            string? pauseStartedAt,
            long? pauseStartedAtMs,
            int? pauseAlertSeconds,
            bool? pauseAlertSent,
            string source)
        {
            bool hasAnyPauseField =
                isPaused.HasValue ||
                pauseRemainingCount.HasValue ||
                dailyPauseCount.HasValue ||
                pauseElapsedSeconds.HasValue ||
                pauseStartedAt != null ||
                pauseStartedAtMs.HasValue ||
                pauseAlertSeconds.HasValue ||
                pauseAlertSent.HasValue;

            if (hasAnyPauseField)
            {
                _timeState.HasServerPauseState = true;
            }

            bool quotaChanged = false;
            if (pauseRemainingCount.HasValue)
            {
                int sanitized = Math.Max(0, pauseRemainingCount.Value);
                if (_timeState.PauseRemainingCount != sanitized)
                {
                    _timeState.PauseRemainingCount = sanitized;
                    quotaChanged = true;
                }
            }

            if (dailyPauseCount.HasValue)
            {
                int sanitized = Math.Max(0, dailyPauseCount.Value);
                if (_timeState.DailyPauseCount != sanitized)
                {
                    _timeState.DailyPauseCount = sanitized;
                    quotaChanged = true;
                }
            }

            if (pauseAlertSeconds.HasValue)
            {
                _timeState.PauseAlertSeconds = Math.Max(0, pauseAlertSeconds.Value);
            }

            if (pauseAlertSent.HasValue)
            {
                _timeState.PauseAlertSent = pauseAlertSent.Value;
            }

            if (pauseElapsedSeconds.HasValue)
            {
                _timeState.PauseElapsedSeconds = Math.Max(0, pauseElapsedSeconds.Value);
            }

            if (isPaused.HasValue && isPaused.Value)
            {
                if (pauseStartedAt != null)
                {
                    _timeState.PauseStartedAt = pauseStartedAt;
                }
                if (pauseStartedAtMs.HasValue)
                {
                    _timeState.PauseStartedAtMs = pauseStartedAtMs.Value;
                }
            }
            else if (isPaused.HasValue && !isPaused.Value)
            {
                _timeState.PauseStartedAt = null;
                _timeState.PauseStartedAtMs = null;
                _timeState.PauseElapsedSeconds = 0;
                _timeState.PauseAlertSent = false;
            }
            else
            {
                if (pauseStartedAt != null) _timeState.PauseStartedAt = pauseStartedAt;
                if (pauseStartedAtMs.HasValue) _timeState.PauseStartedAtMs = pauseStartedAtMs.Value;
            }

            bool pauseChanged = isPaused.HasValue && isPaused.Value != IsPaused;
            if (pauseChanged)
            {
                SimpleLogger.Log($"[Pause] {source} 응답으로 일시정지 상태 변경: {IsPaused} -> {isPaused!.Value} (남은 횟수={_timeState.PauseRemainingCount}/{_timeState.DailyPauseCount}, 경과 초={_timeState.PauseElapsedSeconds}s)");
                IsPaused = isPaused.Value;
                _timeState.IsPaused = IsPaused;
                PauseStateChanged?.Invoke(IsPaused);
            }

            if (quotaChanged || (pauseRemainingCount.HasValue && dailyPauseCount.HasValue))
            {
                PauseQuotaChanged?.Invoke(_timeState.PauseRemainingCount, _timeState.DailyPauseCount);
            }

            return pauseChanged;
        }

        private async Task SendHeartbeatAsync()
        {
            try
            {
                var snapshot = await Task.Run(() => _processMonitor.CollectSnapshot());
                _lastDetectedGames = snapshot.DetectedGames?.ToList() ?? new List<string>();
                TelemetryUpdated?.Invoke(snapshot);

                var request = new HeartbeatRequest
                {
                    MacAddress = TargetMac,
                    // 서버가 자체 승인된 일시정지 세션만 인정하므로 클라이언트에서 isPaused를 밀어 넣지 않음
                    IsPaused = null,
                    ActiveProcess = snapshot.ActiveProcess,
                    TopProcesses = snapshot.MergedProcesses,
                    Timestamp = DateTimeOffset.Now.ToString("o"),
                    IsGameRunning = snapshot.IsGameRunning,
                    DetectedGames = _lastDetectedGames
                };

                string url = $"{BaseApiUrl}/api/client/heartbeat";
                using var httpRequest = CreateClientRequest(
                    HttpMethod.Post,
                    url,
                    JsonContent.Create(request, AppJsonContext.Default.HeartbeatRequest));
                using var response = await _httpClient.SendAsync(httpRequest);

                string responseBody = await response.Content.ReadAsStringAsync();

                if (response.StatusCode == HttpStatusCode.Unauthorized || response.StatusCode == HttpStatusCode.Forbidden)
                {
                    SetConnectionHealthy(false);
                    HandleAuthErrorResponse("heartbeat", response.StatusCode);
                    return;
                }

                if (!response.IsSuccessStatusCode)
                {
                    SetConnectionHealthy(false);
                    SimpleLogger.Log($"[Heartbeat] 전송 실패 ({url}) HTTP {(int)response.StatusCode} {response.ReasonPhrase}: {responseBody}");
                    return;
                }

                SetConnectionHealthy(true);
                LockServerUrlIfNeeded();

                HeartbeatResponse? hb = null;
                try
                {
                    hb = JsonSerializer.Deserialize(responseBody, AppJsonContext.Default.HeartbeatResponse);
                }
                catch (Exception jsonEx)
                {
                    SimpleLogger.LogError($"[Heartbeat] 응답 JSON 파싱 실패: {responseBody}", jsonEx);
                    return;
                }

                if (hb == null) return;

                if (hb.AllowMaintenanceExit)
                {
                    SimpleLogger.Log("[Heartbeat] 서버에서 유지보수 종료 승인 수신");
                    MaintenanceExitAuthorized?.Invoke();
                }

                var incomingMessages = hb.EffectiveMessages;
                if (incomingMessages != null && incomingMessages.Count > 0)
                {
                    SimpleLogger.Log($"[Heartbeat] 대기 메시지 수신: {incomingMessages.Count}건");
                    ProcessIncomingMessages(incomingMessages);
                }

                bool pauseChangedFromHeartbeat = ApplyPauseStateFromServer(
                    isPaused: hb.EffectiveIsPaused,
                    pauseRemainingCount: hb.PauseRemainingCount,
                    dailyPauseCount: hb.DailyPauseCount,
                    pauseElapsedSeconds: hb.PauseElapsedSeconds,
                    pauseStartedAt: hb.PauseStartedAt,
                    pauseStartedAtMs: hb.PauseStartedAtMs,
                    pauseAlertSeconds: hb.PauseAlertSeconds,
                    pauseAlertSent: hb.PauseAlertSent,
                    source: "heartbeat");

                ApplyServerTimeState(
                    effectiveSeconds: hb.ResolvedEffectiveRemainingSeconds,
                    nominalSeconds: hb.ResolvedNominalRemainingSeconds,
                    deductionMultiplier: hb.DeductionMultiplier,
                    timeMultiplier: hb.TimeMultiplier,
                    activityMultiplier: hb.ActivityMultiplier,
                    isGaming: hb.ResolvedIsGaming,
                    isPaused: hb.EffectiveIsPaused,
                    shouldShutdown: hb.ShouldShutdown,
                    clientName: null,
                    lastBootedAt: null,
                    forceTimeSync: pauseChangedFromHeartbeat
                );

                if (_hasServerTimeState)
                {
                    CheckAndNotify(_timeState.DisplayEffectiveSeconds);
                }
            }
            catch (Exception ex)
            {
                SetConnectionHealthy(false);
                SimpleLogger.LogError("[Heartbeat] 전송 중 예외 발생", ex);
            }
        }

        public Task<PauseActionResult> PauseAsync()
        {
            return SendPauseActionAsync(isPauseRequest: true);
        }

        public Task<PauseActionResult> ResumeAsync()
        {
            return SendPauseActionAsync(isPauseRequest: false);
        }

        private async Task<PauseActionResult> SendPauseActionAsync(bool isPauseRequest)
        {
            string endpoint = isPauseRequest ? "/api/client/pause" : "/api/client/resume";
            string actionLabel = isPauseRequest ? "pause" : "resume";
            string url = $"{BaseApiUrl}{endpoint}";

            try
            {
                var payload = new PauseApiRequest
                {
                    MacAddress = TargetMac
                };

                using var httpRequest = CreateClientRequest(
                    HttpMethod.Post,
                    url,
                    JsonContent.Create(payload, AppJsonContext.Default.PauseApiRequest));
                using var response = await _httpClient.SendAsync(httpRequest);
                string responseBody = await response.Content.ReadAsStringAsync();

                PauseApiResponse? data = null;
                if (!string.IsNullOrWhiteSpace(responseBody))
                {
                    try
                    {
                        data = JsonSerializer.Deserialize(responseBody, AppJsonContext.Default.PauseApiResponse);
                    }
                    catch (Exception jsonEx)
                    {
                        SimpleLogger.LogError($"[Pause] {actionLabel} 응답 JSON 파싱 실패: {responseBody}", jsonEx);
                    }
                }

                if (response.StatusCode == HttpStatusCode.Unauthorized || response.StatusCode == HttpStatusCode.Forbidden)
                {
                    HandleAuthErrorResponse(actionLabel, response.StatusCode);
                }

                // 실패(409 포함) 응답에도 서버 상태 필드가 내려오면 즉시 동기화 (Single Source of Truth)
                if (data != null)
                {
                    bool? resolvedIsPaused = data.EffectiveIsPaused;
                    bool pauseChanged = ApplyPauseStateFromServer(
                        isPaused: resolvedIsPaused,
                        pauseRemainingCount: data.PauseRemainingCount,
                        dailyPauseCount: data.DailyPauseCount,
                        pauseElapsedSeconds: data.PauseElapsedSeconds,
                        pauseStartedAt: data.PauseStartedAt,
                        pauseStartedAtMs: data.PauseStartedAtMs,
                        pauseAlertSeconds: data.PauseAlertSeconds,
                        pauseAlertSent: data.PauseAlertSent,
                        source: actionLabel);

                    ApplyServerTimeState(
                        effectiveSeconds: data.ResolvedEffectiveRemainingSeconds,
                        nominalSeconds: data.ResolvedNominalRemainingSeconds,
                        deductionMultiplier: data.DeductionMultiplier,
                        timeMultiplier: data.TimeMultiplier,
                        activityMultiplier: data.ActivityMultiplier,
                        isGaming: data.ResolvedIsGaming,
                        isPaused: resolvedIsPaused,
                        shouldShutdown: data.ShouldShutdown ?? _timeState.ShouldShutdown,
                        clientName: null,
                        lastBootedAt: null,
                        forceTimeSync: pauseChanged);
                }

                if (!response.IsSuccessStatusCode || data?.Ok == false)
                {
                    int statusCode = (int)response.StatusCode;
                    string fallbackError = response.StatusCode == HttpStatusCode.Conflict
                        ? "오늘의 일시정지 횟수를 모두 사용했습니다."
                        : (isPauseRequest
                            ? $"일시정지 요청에 실패했습니다. (HTTP {statusCode})"
                            : $"일시정지 해제 요청에 실패했습니다. (HTTP {statusCode})");
                    string errorMessage = data?.ResolvedErrorMessage ?? fallbackError;

                    SimpleLogger.Log($"[Pause] {actionLabel} 실패 (HTTP {statusCode}, code={data?.Code}): {errorMessage}");
                    return new PauseActionResult
                    {
                        Ok = false,
                        StatusCode = statusCode,
                        Code = data?.Code,
                        ErrorMessage = errorMessage
                    };
                }

                SimpleLogger.Log($"[Pause] {actionLabel} 성공 (HTTP {(int)response.StatusCode}, already_paused={data?.AlreadyPaused}, isPaused={IsPaused}, quota={_timeState.PauseRemainingCount}/{_timeState.DailyPauseCount})");
                return new PauseActionResult
                {
                    Ok = true,
                    StatusCode = (int)response.StatusCode,
                    AlreadyPaused = data?.AlreadyPaused ?? false,
                    Code = data?.Code
                };
            }
            catch (Exception ex)
            {
                SimpleLogger.LogError($"[Pause] {actionLabel} 요청 중 예외 발생", ex);
                return new PauseActionResult
                {
                    Ok = false,
                    ErrorMessage = "서버와 통신하지 못했습니다. 네트워크 연결을 확인하세요."
                };
            }
        }

        public async Task<bool> SendChatMessageAsync(string content)
        {
            string trimmed = content.Trim();
            if (string.IsNullOrEmpty(trimmed)) return false;

            string localId = $"local-{Guid.NewGuid():N}";
            var localEcho = new ChatMessageDto
            {
                Id = localId,
                Direction = "client_to_admin",
                Sender = "client",
                Text = trimmed,
                Content = trimmed,
                Timestamp = DateTimeOffset.Now.ToString("o")
            };
            ChatMessageReceived?.Invoke(localEcho);

            string url = $"{BaseApiUrl}/api/client/message";
            try
            {
                var request = new ChatMessageRequest
                {
                    MacAddress = TargetMac,
                    Message = trimmed,
                    SenderName = string.IsNullOrWhiteSpace(_clientName) ? null : _clientName
                };

                using var httpRequest = CreateClientRequest(
                    HttpMethod.Post,
                    url,
                    JsonContent.Create(request, AppJsonContext.Default.ChatMessageRequest));
                using var response = await _httpClient.SendAsync(httpRequest);

                string responseBody = await response.Content.ReadAsStringAsync();
                if (!response.IsSuccessStatusCode)
                {
                    if (response.StatusCode == HttpStatusCode.Unauthorized || response.StatusCode == HttpStatusCode.Forbidden)
                    {
                        HandleAuthErrorResponse("message", response.StatusCode);
                    }
                    string error = $"HTTP {(int)response.StatusCode}";
                    SimpleLogger.Log($"[Chat] 메시지 전송 실패 ({url}) {error} {response.ReasonPhrase}: {responseBody}");
                    ChatMessageSendFailed?.Invoke(localId, error);
                    return false;
                }

                SimpleLogger.Log($"[Chat] 메시지 전송 성공 ({url}): {trimmed}");
                return true;
            }
            catch (Exception ex)
            {
                SimpleLogger.LogError($"[Chat] 메시지 전송 중 예외 발생 ({url})", ex);
                ChatMessageSendFailed?.Invoke(localId, ex.Message);
                return false;
            }
        }

        public async Task PollMessagesAsync()
        {
            string url = $"{BaseApiUrl}/api/client/messages/pending?mac={Uri.EscapeDataString(TargetMac)}";
            try
            {
                using var httpRequest = CreateClientRequest(HttpMethod.Get, url);
                using var response = await _httpClient.SendAsync(httpRequest);
                string responseBody = await response.Content.ReadAsStringAsync();

                if (!response.IsSuccessStatusCode)
                {
                    if (response.StatusCode == HttpStatusCode.Unauthorized || response.StatusCode == HttpStatusCode.Forbidden)
                    {
                        HandleAuthErrorResponse("messages/pending", response.StatusCode);
                    }
                    SimpleLogger.Log($"[Chat] 대기 메시지 조회 실패 ({url}) HTTP {(int)response.StatusCode} {response.ReasonPhrase}: {responseBody}");
                    return;
                }

                var parsed = JsonSerializer.Deserialize(responseBody, AppJsonContext.Default.ChatMessagesResponse);
                var incomingMessages = parsed?.EffectiveMessages;
                if (incomingMessages != null && incomingMessages.Count > 0)
                {
                    SimpleLogger.Log($"[Chat] 대기 메시지 조회 수신: {incomingMessages.Count}건");
                    ProcessIncomingMessages(incomingMessages);
                }
            }
            catch (Exception ex)
            {
                SimpleLogger.LogError($"[Chat] 대기 메시지 조회 중 예외 발생 ({url})", ex);
            }
        }

        public async Task<MaintenanceExitVerifyResult> VerifyMaintenanceExitTokenAsync(string token)
        {
            if (string.IsNullOrWhiteSpace(token))
            {
                return new MaintenanceExitVerifyResult
                {
                    Ok = false,
                    Message = "인증 코드를 입력해 주세요."
                };
            }

            string trimmed = token.Trim();
#if DEBUG
            // Release 빌드에서는 컴파일에서 완전히 제외됩니다.
            if (trimmed == "1234")
            {
                SimpleLogger.Log("[Maintenance] DEBUG 빌드 전용 종료 토큰(1234) 승인");
                return new MaintenanceExitVerifyResult { Ok = true };
            }
#endif

            // 서버 429 쿨다운 중이면 불필요한 재전송 차단
            TimeSpan cooldown = GetMaintenanceExitCooldownRemaining();
            if (cooldown > TimeSpan.Zero)
            {
                int remainingSeconds = (int)Math.Ceiling(cooldown.TotalSeconds);
                SimpleLogger.Log($"[Maintenance] 429 쿨다운 중이므로 서버 재전송 생략 ({remainingSeconds}초 남음)");
                return new MaintenanceExitVerifyResult
                {
                    Ok = false,
                    StatusCode = (int)HttpStatusCode.TooManyRequests,
                    RetryAfterSeconds = remainingSeconds,
                    Message = $"요청 시도 횟수가 초과되었습니다. {remainingSeconds}초 후에 다시 시도하세요."
                };
            }

            // 온라인 검증 전용: POST /api/client/maintenance-exit ({ macAddress, code }, x-client-token 포함)
            try
            {
                string url = $"{BaseApiUrl}/api/client/maintenance-exit";
                var request = new MaintenanceExitRequest
                {
                    MacAddress = TargetMac,
                    Code = trimmed
                };

                using var httpRequest = CreateClientRequest(
                    HttpMethod.Post,
                    url,
                    JsonContent.Create(request, AppJsonContext.Default.MaintenanceExitRequest));
                using var response = await _httpClient.SendAsync(httpRequest);
                MaintenanceExitResponse? result = null;
                try
                {
                    result = await response.Content.ReadFromJsonAsync(AppJsonContext.Default.MaintenanceExitResponse);
                }
                catch
                {
                    // 비JSON 응답은 아래 기본 메시지로 처리
                }

                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    int retryAfterSeconds = ParseRetryAfterSeconds(response);
                    _maintenanceExitCooldownUntilUtc = DateTimeOffset.UtcNow.AddSeconds(retryAfterSeconds);
                    SimpleLogger.Log($"[Maintenance] 서버 요청 제한 응답 (HTTP 429, Retry-After={retryAfterSeconds}s)");

                    return new MaintenanceExitVerifyResult
                    {
                        Ok = false,
                        StatusCode = (int)HttpStatusCode.TooManyRequests,
                        RetryAfterSeconds = retryAfterSeconds,
                        Message = !string.IsNullOrWhiteSpace(result?.Message)
                            ? result.Message
                            : $"시도 횟수가 초과되었습니다. {retryAfterSeconds}초 후에 다시 시도하세요."
                    };
                }

                if (response.StatusCode == HttpStatusCode.Unauthorized)
                {
                    SimpleLogger.Log("[Maintenance] 서버 검증 거부 (HTTP 401): 토큰 오류 또는 잘못된/만료된 OTP 코드");
                    return new MaintenanceExitVerifyResult
                    {
                        Ok = false,
                        StatusCode = (int)HttpStatusCode.Unauthorized,
                        Message = !string.IsNullOrWhiteSpace(result?.Message)
                            ? result.Message
                            : "인증 토큰 오류 또는 잘못되거나 만료된 OTP 코드입니다. (HTTP 401)"
                    };
                }

                if (response.StatusCode == HttpStatusCode.Forbidden)
                {
                    SimpleLogger.Log("[Maintenance] 서버 검증 거부 (HTTP 403): 이미 사용된 OTP(replay) 또는 MAC 불일치");
                    return new MaintenanceExitVerifyResult
                    {
                        Ok = false,
                        StatusCode = (int)HttpStatusCode.Forbidden,
                        Message = !string.IsNullOrWhiteSpace(result?.Message)
                            ? result.Message
                            : "이미 사용된 OTP 코드이거나 MAC 주소가 일치하지 않습니다. (HTTP 403)"
                    };
                }

                if (!response.IsSuccessStatusCode)
                {
                    int statusCode = (int)response.StatusCode;
                    SimpleLogger.Log($"[Maintenance] 서버 검증 실패 (HTTP {statusCode})");
                    return new MaintenanceExitVerifyResult
                    {
                        Ok = false,
                        StatusCode = statusCode,
                        Message = !string.IsNullOrWhiteSpace(result?.Message)
                            ? result.Message
                            : $"서버 오류가 발생했습니다. (HTTP {statusCode})"
                    };
                }

                if (result?.Ok == true)
                {
                    _maintenanceExitCooldownUntilUtc = null;
                    return new MaintenanceExitVerifyResult
                    {
                        Ok = true,
                        StatusCode = (int)response.StatusCode,
                        Message = result.Message
                    };
                }

                return new MaintenanceExitVerifyResult
                {
                    Ok = false,
                    StatusCode = (int)response.StatusCode,
                    Message = !string.IsNullOrWhiteSpace(result?.Message)
                        ? result.Message
                        : "유효하지 않은 유지보수 종료 코드입니다."
                };
            }
            catch (Exception ex)
            {
                SimpleLogger.LogError("[Maintenance] 토큰 검증 실패", ex);
                return new MaintenanceExitVerifyResult
                {
                    Ok = false,
                    Message = "서버와 통신하지 못했습니다. 네트워크 연결을 확인한 뒤 다시 시도하세요."
                };
            }
        }

        private static int ParseRetryAfterSeconds(HttpResponseMessage response)
        {
            var retryAfter = response.Headers.RetryAfter;
            if (retryAfter != null)
            {
                if (retryAfter.Delta.HasValue)
                {
                    return Math.Clamp((int)Math.Ceiling(retryAfter.Delta.Value.TotalSeconds), 1, MaxRateLimitCooldownSeconds);
                }

                if (retryAfter.Date.HasValue)
                {
                    double seconds = (retryAfter.Date.Value - DateTimeOffset.UtcNow).TotalSeconds;
                    if (seconds > 0)
                    {
                        return Math.Clamp((int)Math.Ceiling(seconds), 1, MaxRateLimitCooldownSeconds);
                    }
                }
            }

            return DefaultRateLimitCooldownSeconds;
        }

        private void ProcessIncomingMessages(IEnumerable<ChatMessageDto> messages)
        {
            bool updated = false;
            foreach (var msg in messages)
            {
                if (!string.IsNullOrWhiteSpace(msg.Id))
                {
                    if (!_seenMessageIds.Add(msg.Id))
                    {
                        continue;
                    }

                    if (long.TryParse(msg.Id, out long numericId) && numericId > _settings.LastMessageId)
                    {
                        _settings.LastMessageId = numericId;
                        updated = true;
                    }
                }

                string text = msg.DisplayText;
                if (string.IsNullOrWhiteSpace(text))
                {
                    continue;
                }

                ChatMessageReceived?.Invoke(msg);

                if (!msg.IsFromClient)
                {
                    ShowToastNotification("관리자 메시지", text, "action=open_chat");
                }
            }

            if (updated)
            {
                ClientSettingsStore.Save(_settings);
            }
        }

        private static readonly string[] VirtualAdapterKeywords =
        {
            "vEthernet",
            "Hyper-V",
            "Virtual",
            "VMware",
            "VirtualBox",
            "WSL",
            "Docker",
            "Tailscale",
            "WireGuard",
            "ZeroTier",
            "TAP",
            "TUN",
            "VPN",
            "Bluetooth",
            "Pseudo"
        };

        private static bool IsVirtualAdapter(NetworkInterface nic)
        {
            if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
            {
                return true;
            }

            string name = nic.Name ?? string.Empty;
            string description = nic.Description ?? string.Empty;

            return VirtualAdapterKeywords.Any(keyword =>
                name.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                description.Contains(keyword, StringComparison.OrdinalIgnoreCase));
        }

        private static bool HasValidMac(NetworkInterface nic)
        {
            byte[] bytes = nic.GetPhysicalAddress().GetAddressBytes();
            return bytes.Length == 6 && bytes.Any(b => b != 0);
        }

        private static bool HasDefaultGateway(NetworkInterface nic)
        {
            try
            {
                return nic.GetIPProperties().GatewayAddresses.Any(g =>
                    g.Address != null &&
                    !IPAddress.Any.Equals(g.Address) &&
                    !IPAddress.IPv6Any.Equals(g.Address) &&
                    !IPAddress.None.Equals(g.Address));
            }
            catch
            {
                return false;
            }
        }

        private string GetLocalMacAddress()
        {
            try
            {
                var candidates = NetworkInterface.GetAllNetworkInterfaces()
                    .Where(i => i.OperationalStatus == OperationalStatus.Up && HasValidMac(i))
                    .ToList();

                bool IsPhysicalType(NetworkInterface i) =>
                    i.NetworkInterfaceType == NetworkInterfaceType.Ethernet ||
                    i.NetworkInterfaceType == NetworkInterfaceType.Wireless80211;

                // 1순위: 물리 Ethernet/Wi-Fi + 가상 어댑터 제외 + 기본 게이트웨이 존재
                var nic = candidates.FirstOrDefault(i =>
                    IsPhysicalType(i) && !IsVirtualAdapter(i) && HasDefaultGateway(i));

                // 2순위: 물리 Ethernet/Wi-Fi + 가상 어댑터 제외
                nic ??= candidates.FirstOrDefault(i =>
                    IsPhysicalType(i) && !IsVirtualAdapter(i));

                // 3순위: Ethernet/Wi-Fi + 기본 게이트웨이 존재
                nic ??= candidates.FirstOrDefault(i =>
                    IsPhysicalType(i) && HasDefaultGateway(i));

                // 4순위: 비-루프백 + 가상 어댑터 제외
                nic ??= candidates.FirstOrDefault(i =>
                    i.NetworkInterfaceType != NetworkInterfaceType.Loopback && !IsVirtualAdapter(i));

                // 5순위: 비-루프백 폴백
                nic ??= candidates.FirstOrDefault(i =>
                    i.NetworkInterfaceType != NetworkInterfaceType.Loopback);

                if (nic != null)
                {
                    byte[] bytes = nic.GetPhysicalAddress().GetAddressBytes();
                    string mac = string.Join(":", bytes.Select(b => b.ToString("x2")));
                    SimpleLogger.Log($"[추출 성공] 연결된 NIC: {nic.Name} ({nic.Description}), MAC: {mac}");
                    return mac;
                }
            }
            catch (Exception ex)
            {
                SimpleLogger.LogError("[MAC 추출 실패 예외 발생]", ex);
            }

            SimpleLogger.LogError("[MAC 추출 실패] 조건에 맞는 어댑터를 찾지 못해 기본값 사용");
            return "d8:bb:c1:cd:2d:50";
        }

        private void CheckAndNotify(int remainingSeconds)
        {
            ResetFlagsIfRecharged(remainingSeconds);

            CheckThreshold(remainingSeconds, 3600, Enable60Min, "1시간", "1시간.mp3");
            CheckThreshold(remainingSeconds, 1800, Enable30Min, "30분", "30분.mp3");
            CheckThreshold(remainingSeconds, 900, Enable15Min, "15분", "15분.mp3");
            CheckThreshold(remainingSeconds, 600, Enable10Min, "10분", "10분.mp3");
            CheckThreshold(remainingSeconds, 300, Enable5Min, "5분", "5분.mp3");
        }

        private void CheckThreshold(int currentSec, int thresholdSec, bool isEnabled, string timeLabel, string timeAudioFile)
        {
            if (!isEnabled) return;

            if (currentSec <= thresholdSec && !_notifiedMap[thresholdSec])
            {
                _notifiedMap[thresholdSec] = true;
                Notification(timeLabel, timeAudioFile);
            }
        }

        public void TestNotification(string timeLabel, string timeAudioFile)
        {
            Notification(timeLabel, timeAudioFile);
        }

        private static bool ShouldApplyServerSeconds(
            double currentSeconds,
            int incomingSeconds,
            bool forceSync)
        {
            if (forceSync)
            {
                return true;
            }

            double sanitized = Math.Max(0, incomingSeconds);
            double upwardDelta = sanitized - currentSeconds;

            // 서버 값이 로컬보다 작거나(차감 반영), 데드밴드를 초과해 크게 증가한 경우(충전/보정)만 즉시 반영
            return upwardDelta <= 0 || upwardDelta > ServerSyncUpwardDeadbandSeconds;
        }

        private void ApplyServerTimeState(
            int? effectiveSeconds,
            int? nominalSeconds,
            double? deductionMultiplier,
            double? timeMultiplier,
            double? activityMultiplier,
            bool? isGaming,
            bool? isPaused,
            bool shouldShutdown,
            string? clientName,
            string? lastBootedAt,
            bool forceTimeSync = false)
        {
            bool changed = false;
            bool pauseChanged = isPaused.HasValue && isPaused.Value != _timeState.IsPaused;
            bool multiplierChanged = deductionMultiplier.HasValue &&
                                     Math.Abs(Math.Max(0, deductionMultiplier.Value) - _timeState.DeductionMultiplier) > 0.001;
            bool gamingChanged = isGaming.HasValue && isGaming.Value != _timeState.IsGaming;

            bool forceNominalSync = forceTimeSync || !_hasFreshServerSync || pauseChanged;
            bool forceEffectiveSync = forceNominalSync || multiplierChanged || gamingChanged;

            if (!string.IsNullOrWhiteSpace(clientName))
            {
                _timeState.ClientName = clientName.Trim();
                changed = true;
            }

            if (!string.IsNullOrWhiteSpace(lastBootedAt))
            {
                _timeState.LastBootedAt = lastBootedAt;
                changed = true;
            }

            if (effectiveSeconds.HasValue)
            {
                if (ShouldApplyServerSeconds(_timeState.EffectiveRemainingSeconds, effectiveSeconds.Value, forceEffectiveSync))
                {
                    _timeState.EffectiveRemainingSeconds = Math.Max(0, effectiveSeconds.Value);
                    changed = true;
                }
                _hasServerTimeState = true;
                _hasFreshServerSync = true;
            }

            if (nominalSeconds.HasValue)
            {
                if (ShouldApplyServerSeconds(_timeState.NominalRemainingSeconds, nominalSeconds.Value, forceNominalSync))
                {
                    _timeState.NominalRemainingSeconds = Math.Max(0, nominalSeconds.Value);
                    changed = true;
                }
                _hasServerTimeState = true;
                _hasFreshServerSync = true;
            }

            if (deductionMultiplier.HasValue)
            {
                _timeState.DeductionMultiplier = Math.Max(0, deductionMultiplier.Value);
                changed = true;
            }

            if (timeMultiplier.HasValue)
            {
                _timeState.TimeMultiplier = Math.Max(0, timeMultiplier.Value);
                changed = true;
            }

            if (activityMultiplier.HasValue)
            {
                _timeState.ActivityMultiplier = Math.Max(0, activityMultiplier.Value);
                changed = true;
            }

            if (isGaming.HasValue)
            {
                _timeState.IsGaming = isGaming.Value;
                changed = true;
            }

            if (isPaused.HasValue)
            {
                _timeState.IsPaused = isPaused.Value;
                changed = true;
            }

            _timeState.ShouldShutdown = shouldShutdown;

            if (_hasServerTimeState)
            {
                if (_timeState.IsShutdownRequired)
                {
                    SimpleLogger.Log($"[ShutdownCheck] 종료 조건 충족 (should_shutdown={_timeState.ShouldShutdown}, nominal={_timeState.DisplayNominalSeconds}s, effective={_timeState.DisplayEffectiveSeconds}s)");
                }
                if (changed || shouldShutdown)
                {
                    PersistCurrentState();
                    TimeStateUpdated?.Invoke(_timeState.Clone());
                }
            }
        }

        private void OnCountdownTick()
        {
            if (!_hasServerTimeState)
            {
                return;
            }

            if (IsPaused || _timeState.IsPaused)
            {
                if (_timeState.PauseStartedAtMs.HasValue)
                {
                    long elapsedMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - _timeState.PauseStartedAtMs.Value;
                    _timeState.PauseElapsedSeconds = elapsedMs > 0
                        ? (int)Math.Floor(elapsedMs / 1000.0)
                        : 0;
                }
                else
                {
                    _timeState.PauseElapsedSeconds = Math.Max(0, _timeState.PauseElapsedSeconds + 1);
                }

                TimeStateUpdated?.Invoke(_timeState.Clone());
                return;
            }

            double multiplier = Math.Max(0, _timeState.DeductionMultiplier);
            _timeState.EffectiveRemainingSeconds = Math.Max(0, _timeState.EffectiveRemainingSeconds - 1.0);
            _timeState.NominalRemainingSeconds = Math.Max(0, _timeState.NominalRemainingSeconds - multiplier);

            _countdownTickCount++;
            if (_countdownTickCount % 5 == 0)
            {
                PersistCurrentState();
            }

            TimeStateUpdated?.Invoke(_timeState.Clone());
        }

        private void RestoreLastState()
        {
            var saved = ClientSettingsStore.LoadLastState();
            if (saved?.TimeState == null)
            {
                return;
            }

            TimeSpan age = DateTimeOffset.UtcNow - saved.SavedAtUtc;
            // 너무 오래된 상태(24시간 초과)는 복원하지 않음
            if (age.TotalHours > 24 || age < TimeSpan.FromMinutes(-5))
            {
                return;
            }

            var st = saved.TimeState;
            double elapsedSeconds = Math.Clamp(age.TotalSeconds, 0, 300);

            _timeState.ClientName = st.ClientName;
            _timeState.LastBootedAt = st.LastBootedAt;
            _timeState.DeductionMultiplier = Math.Max(0, st.DeductionMultiplier);
            _timeState.TimeMultiplier = Math.Max(0, st.TimeMultiplier);
            _timeState.ActivityMultiplier = Math.Max(0, st.ActivityMultiplier);
            _timeState.IsGaming = st.IsGaming;
            // 일시정지 상태는 서버 단일 진실 공급원만 사용하므로 로컬 스냅샷에서는 false로 시작
            _timeState.IsPaused = false;
            _timeState.ShouldShutdown = st.ShouldShutdown;

            if (st.IsPaused)
            {
                _timeState.EffectiveRemainingSeconds = Math.Max(0, st.EffectiveRemainingSeconds);
                _timeState.NominalRemainingSeconds = Math.Max(0, st.NominalRemainingSeconds);
            }
            else
            {
                double multiplier = Math.Max(0, st.DeductionMultiplier);
                _timeState.EffectiveRemainingSeconds = Math.Max(0, st.EffectiveRemainingSeconds - elapsedSeconds);
                _timeState.NominalRemainingSeconds = Math.Max(0, st.NominalRemainingSeconds - (elapsedSeconds * multiplier));
            }

            if (!string.IsNullOrWhiteSpace(st.ClientName))
            {
                _clientName = st.ClientName.Trim();
            }

            _lastDetectedGames = saved.DetectedGames?.ToList() ?? new List<string>();
            IsPaused = false;
            _hasServerTimeState = true;

            SimpleLogger.Log($"[StateRestore] 직전 상태 복원 완료 (경과 {elapsedSeconds:0}초, IsGaming={_timeState.IsGaming}, multiplier={_timeState.DeductionMultiplier}, effective={_timeState.DisplayEffectiveSeconds}s)");

            TimeStateUpdated?.Invoke(_timeState.Clone());

            if (_lastDetectedGames.Count > 0)
            {
                TelemetryUpdated?.Invoke(new ProcessSnapshotResult
                {
                    IsGameRunning = true,
                    DetectedGames = _lastDetectedGames.ToList()
                });
            }
        }

        private void PersistCurrentState()
        {
            if (!_hasServerTimeState)
            {
                return;
            }

            var snapshot = new PersistedClientState
            {
                TimeState = _timeState.Clone(),
                DetectedGames = _lastDetectedGames.ToList(),
                SavedAtUtc = DateTimeOffset.UtcNow
            };

            ClientSettingsStore.SaveLastState(snapshot);
        }

        public void Notification(string timeLabel, string timeAudioFile)
        {
            string message = _hasServerTimeState
                ? $"실질 남은 시간이 {timeLabel} 남았습니다.\n남은 시간: {RemainingTimeState.FormatHoursMinutes(_timeState.DisplayNominalSeconds)} · {_timeState.FormatMultiplierBadge()}"
                : $"남은 시간이 {timeLabel} 남았습니다.";

            ShowToastNotification("PC 사용시간", message);
            _audioPlayer.PlaySequence(new[]
            {
                "남은시간.mp3",
                timeAudioFile,
                "남았습니다.mp3"
            });
        }

        private void ResetFlagsIfRecharged(int currentSec)
        {
            foreach (var key in _notifiedMap.Keys.ToList())
            {
                if (currentSec > key + 30)
                {
                    _notifiedMap[key] = false;
                }
            }
        }

        public void ShowToastNotification(string title, string content, string? argument = null)
        {
            try
            {
                var builder = new AppNotificationBuilder()
                    .AddText(title)
                    .AddText(content);

                if (!string.IsNullOrWhiteSpace(argument))
                {
                    foreach (var pair in argument.Split('&', StringSplitOptions.RemoveEmptyEntries))
                    {
                        var kv = pair.Split('=', 2);
                        if (kv.Length == 2)
                        {
                            builder.AddArgument(kv[0], kv[1]);
                        }
                    }
                }

                AppNotificationManager.Default.Show(builder.BuildNotification());
            }
            catch (Exception ex)
            {
                SimpleLogger.LogError("Toast 알림 표시 오류", ex);
            }
        }
    }
}

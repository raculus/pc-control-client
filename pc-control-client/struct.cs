using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace pc_control_client
{
    [JsonSourceGenerationOptions(WriteIndented = false, PropertyNameCaseInsensitive = true)]
    [JsonSerializable(typeof(ClientStatusResponse))]
    [JsonSerializable(typeof(RemainingTimeState))]
    [JsonSerializable(typeof(UdpDiscoveryRequest))]
    [JsonSerializable(typeof(UdpDiscoveryResponse))]
    [JsonSerializable(typeof(HeartbeatRequest))]
    [JsonSerializable(typeof(HeartbeatResponse))]
    [JsonSerializable(typeof(ProcessUsageEntry))]
    [JsonSerializable(typeof(List<ProcessUsageEntry>))]
    [JsonSerializable(typeof(GameListResponse))]
    [JsonSerializable(typeof(GameProcessRule))]
    [JsonSerializable(typeof(List<GameProcessRule>))]
    [JsonSerializable(typeof(List<string>))]
    [JsonSerializable(typeof(PauseApiRequest))]
    [JsonSerializable(typeof(PauseApiResponse))]
    [JsonSerializable(typeof(ChatMessageRequest))]
    [JsonSerializable(typeof(ChatMessageDto))]
    [JsonSerializable(typeof(ChatMessagesResponse))]
    [JsonSerializable(typeof(List<ChatMessageDto>))]
    [JsonSerializable(typeof(MaintenanceExitRequest))]
    [JsonSerializable(typeof(MaintenanceExitResponse))]
    [JsonSerializable(typeof(MaintenanceTotpResponse))]
    [JsonSerializable(typeof(DiscoveryKeyResponse))]
    [JsonSerializable(typeof(PairRequest))]
    [JsonSerializable(typeof(PairResponse))]
    [JsonSerializable(typeof(SecureClientCredentials))]
    [JsonSerializable(typeof(ClientSettings))]
    [JsonSerializable(typeof(PersistedClientState))]
    public partial class AppJsonContext : JsonSerializerContext
    {
    }

    /// <summary>
    /// 기존 상태 조회 응답 DTO (GET /api/client/status-by-mac?mac={mac})
    /// </summary>
    public class ClientStatusResponse
    {
        [JsonPropertyName("id")]
        public int Id { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("remaining_seconds")]
        public int RemainingSeconds { get; set; }

        [JsonPropertyName("total_remaining_seconds")]
        public int? TotalRemainingSeconds { get; set; }

        [JsonPropertyName("effective_remaining_seconds")]
        public int? EffectiveRemainingSeconds { get; set; }

        [JsonPropertyName("nominal_remaining_seconds")]
        public int? NominalRemainingSeconds { get; set; }

        [JsonPropertyName("deduction_multiplier")]
        public double? DeductionMultiplier { get; set; }

        [JsonPropertyName("time_multiplier")]
        public double? TimeMultiplier { get; set; }

        [JsonPropertyName("activity_multiplier")]
        public double? ActivityMultiplier { get; set; }

        [JsonPropertyName("isGaming")]
        public bool? IsGaming { get; set; }

        [JsonPropertyName("is_gaming")]
        public bool? IsGamingSnake { get; set; }

        [JsonIgnore]
        public int ResolvedEffectiveRemainingSeconds =>
            EffectiveRemainingSeconds ?? TotalRemainingSeconds ?? RemainingSeconds;

        [JsonIgnore]
        public int ResolvedNominalRemainingSeconds =>
            NominalRemainingSeconds ?? TotalRemainingSeconds ?? RemainingSeconds;

        [JsonIgnore]
        public bool? ResolvedIsGaming => IsGaming ?? IsGamingSnake;

        [JsonPropertyName("hours")]
        public int Hours { get; set; }

        [JsonPropertyName("minutes")]
        public int Minutes { get; set; }

        [JsonPropertyName("should_shutdown")]
        public bool ShouldShutdown { get; set; }

        [JsonPropertyName("last_booted_at")]
        public string? LastBootedAt { get; set; }

        [JsonPropertyName("is_paused")]
        public bool? IsPaused { get; set; }

        [JsonPropertyName("isPaused")]
        public bool? IsPausedCamel { get; set; }

        [JsonIgnore]
        public bool? EffectiveIsPaused => IsPausedCamel ?? IsPaused;

        [JsonPropertyName("pause_remaining_count")]
        public int? PauseRemainingCount { get; set; }

        [JsonPropertyName("daily_pause_count")]
        public int? DailyPauseCount { get; set; }

        [JsonPropertyName("pause_elapsed_seconds")]
        public int? PauseElapsedSeconds { get; set; }

        [JsonPropertyName("pause_started_at")]
        public string? PauseStartedAt { get; set; }

        [JsonPropertyName("pause_started_at_ms")]
        public long? PauseStartedAtMs { get; set; }

        [JsonPropertyName("pause_alert_seconds")]
        public int? PauseAlertSeconds { get; set; }

        [JsonPropertyName("pause_alert_sent")]
        public bool? PauseAlertSent { get; set; }

        [JsonPropertyName("server_id")]
        public string? ServerId { get; set; }

        [JsonPropertyName("totp_secret")]
        public string? TotpSecret { get; set; }

        [JsonPropertyName("client_api_token")]
        public string? ClientApiToken { get; set; }

        [JsonPropertyName("discovery_secret")]
        public string? DiscoverySecret { get; set; }
    }

    /// <summary>
    /// UDP Broadcast 탐색 요청
    /// </summary>
    public class UdpDiscoveryRequest
    {
        [JsonPropertyName("type")]
        public string Type { get; set; } = "PC_CONTROL_DISCOVER";

        [JsonPropertyName("mac")]
        public string Mac { get; set; } = string.Empty;

        [JsonPropertyName("client_version")]
        public string ClientVersion { get; set; } = "2.0.0";

        [JsonPropertyName("nonce")]
        public string? Nonce { get; set; }
    }

    /// <summary>
    /// UDP Broadcast 탐색 응답
    /// </summary>
    public class UdpDiscoveryResponse
    {
        [JsonPropertyName("type")]
        public string? Type { get; set; }

        [JsonPropertyName("version")]
        public string? Version { get; set; }

        [JsonPropertyName("host")]
        public string? Host { get; set; }

        [JsonPropertyName("port")]
        [JsonConverter(typeof(FlexibleStringConverter))]
        public string? RawPort { get; set; }

        [JsonIgnore]
        public int Port
        {
            get
            {
                string normalized = Services.Ed25519Verifier.NormalizePortString(RawPort);
                return int.TryParse(normalized, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int port)
                    ? port
                    : 0;
            }
            set => RawPort = value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        [JsonPropertyName("base_url")]
        public string? BaseUrl { get; set; }

        [JsonPropertyName("nonce")]
        public string? Nonce { get; set; }

        [JsonPropertyName("server_id")]
        public string? ServerId { get; set; }

        [JsonPropertyName("signature_alg")]
        public string? SignatureAlg { get; set; }

        [JsonPropertyName("signature")]
        public string? Signature { get; set; }

        [JsonPropertyName("public_key_fingerprint")]
        public string? PublicKeyFingerprint { get; set; }
    }

    /// <summary>
    /// 서버 Ed25519 공개키 조회 응답 (GET /api/client/discovery-key)
    /// </summary>
    public class DiscoveryKeyResponse
    {
        [JsonPropertyName("ok")]
        public bool Ok { get; set; }

        [JsonPropertyName("server_id")]
        public string? ServerId { get; set; }

        [JsonPropertyName("signature_alg")]
        public string? SignatureAlg { get; set; }

        [JsonPropertyName("public_key")]
        public string? PublicKey { get; set; }

        [JsonPropertyName("publicKey")]
        public string? PublicKeyCamel { get; set; }

        [JsonPropertyName("public_key_pem")]
        public string? PublicKeyPem { get; set; }

        [JsonPropertyName("public_key_fingerprint")]
        public string? PublicKeyFingerprint { get; set; }

        [JsonPropertyName("fingerprint")]
        public string? Fingerprint { get; set; }

        [JsonIgnore]
        public string? ResolvedPublicKeyPem =>
            !string.IsNullOrWhiteSpace(PublicKeyPem) ? PublicKeyPem :
            !string.IsNullOrWhiteSpace(PublicKey) ? PublicKey :
            !string.IsNullOrWhiteSpace(PublicKeyCamel) ? PublicKeyCamel : null;

        [JsonIgnore]
        public string? ResolvedFingerprint =>
            !string.IsNullOrWhiteSpace(PublicKeyFingerprint) ? PublicKeyFingerprint :
            !string.IsNullOrWhiteSpace(Fingerprint) ? Fingerprint : null;
    }

    /// <summary>
    /// 클라이언트 자동 연동(페어링) 요청 DTO (POST /api/client/pair)
    /// </summary>
    public class PairRequest
    {
        [JsonPropertyName("macAddress")]
        public string MacAddress { get; set; } = string.Empty;

        [JsonPropertyName("code")]
        public string Code { get; set; } = string.Empty;
    }

    /// <summary>
    /// 클라이언트 자동 연동(페어링) 응답 DTO (POST /api/client/pair)
    /// </summary>
    public class PairResponse
    {
        [JsonPropertyName("ok")]
        public bool Ok { get; set; }

        [JsonPropertyName("api_token")]
        public string? ApiToken { get; set; }

        [JsonPropertyName("pc_id")]
        public int? PcId { get; set; }

        [JsonPropertyName("pc_name")]
        public string? PcName { get; set; }

        [JsonPropertyName("server_id")]
        public string? ServerId { get; set; }

        [JsonPropertyName("algorithm")]
        public string? Algorithm { get; set; }

        [JsonPropertyName("public_key")]
        public string? PublicKey { get; set; }

        [JsonPropertyName("public_key_fingerprint")]
        public string? PublicKeyFingerprint { get; set; }

        [JsonPropertyName("message")]
        public string? Message { get; set; }
    }

    /// <summary>
    /// 페어링 실행 결과 모델 (UI 피드백용)
    /// </summary>
    public sealed class PairResult
    {
        public bool Ok { get; set; }
        public int? StatusCode { get; set; }
        public string? Message { get; set; }
        public int? PcId { get; set; }
        public string? PcName { get; set; }
        public string? ServerId { get; set; }
        public string? PublicKeyFingerprint { get; set; }
        public bool StoredInAdminPath { get; set; }
        public int? RetryAfterSeconds { get; set; }
        public bool IsRateLimited => StatusCode == 429;
    }

    /// <summary>
    /// 관리자 전용 경로에 Windows DPAPI로 암호화 저장되는 보안 자격 증명
    /// (%ProgramData%\PCControlClient\credentials.dat)
    /// </summary>
    public class SecureClientCredentials
    {
        [JsonPropertyName("api_token")]
        public string? ApiToken { get; set; }

        [JsonPropertyName("pc_id")]
        public int? PcId { get; set; }

        [JsonPropertyName("pc_name")]
        public string? PcName { get; set; }

        [JsonPropertyName("server_id")]
        public string? ServerId { get; set; }

        [JsonPropertyName("algorithm")]
        public string? Algorithm { get; set; }

        [JsonPropertyName("public_key")]
        public string? PublicKey { get; set; }

        [JsonPropertyName("public_key_fingerprint")]
        public string? PublicKeyFingerprint { get; set; }

        [JsonPropertyName("paired_at_utc")]
        public DateTimeOffset PairedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// JSON 숫자/문자열을 모두 문자열로 안전하게 역직렬화하는 컨버터
    /// </summary>
    public sealed class FlexibleStringConverter : JsonConverter<string?>
    {
        public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            return reader.TokenType switch
            {
                JsonTokenType.String => reader.GetString(),
                JsonTokenType.Number => reader.TryGetInt64(out long l)
                    ? l.ToString()
                    : reader.GetDouble().ToString(System.Globalization.CultureInfo.InvariantCulture),
                JsonTokenType.Null => null,
                _ => throw new JsonException($"Unexpected token {reader.TokenType} when reading string.")
            };
        }

        public override void Write(Utf8JsonWriter writer, string? value, JsonSerializerOptions options)
        {
            if (value == null)
            {
                writer.WriteNullValue();
            }
            else
            {
                writer.WriteStringValue(value);
            }
        }
    }

    /// <summary>
    /// Heartbeat 전송 요청 (POST /api/client/heartbeat)
    /// </summary>
    public class HeartbeatRequest
    {
        [JsonPropertyName("macAddress")]
        public string MacAddress { get; set; } = string.Empty;

        [JsonPropertyName("isPaused")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? IsPaused { get; set; }

        [JsonPropertyName("activeProcess")]
        public ProcessUsageEntry? ActiveProcess { get; set; }

        [JsonPropertyName("topProcesses")]
        public List<ProcessUsageEntry> TopProcesses { get; set; } = new();

        [JsonPropertyName("timestamp")]
        public string Timestamp { get; set; } = DateTimeOffset.Now.ToString("o");

        [JsonPropertyName("is_game_running")]
        public bool IsGameRunning { get; set; }

        [JsonPropertyName("detected_games")]
        public List<string> DetectedGames { get; set; } = new();
    }

    /// <summary>
    /// 병합된 개별 프로세스 자원 정보
    /// </summary>
    public class ProcessUsageEntry
    {
        [JsonPropertyName("pid")]
        public int Pid { get; set; }

        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("title")]
        public string? WindowTitle { get; set; }

        /// <summary>
        /// 선정 기준 태그: "CPU", "GPU", "MEM", "Active"
        /// </summary>
        [JsonPropertyName("tags")]
        public List<string> Tags { get; set; } = new();

        [JsonPropertyName("cpu")]
        public double CpuPercent { get; set; }

        [JsonPropertyName("gpu")]
        public double GpuPercent { get; set; }

        [JsonPropertyName("memory")]
        public double MemoryMb { get; set; }

        [JsonPropertyName("is_game")]
        public bool IsGame { get; set; }

        [JsonPropertyName("matched_game_name")]
        public string? MatchedGameName { get; set; }

        [JsonPropertyName("reason")]
        public string? GameReason { get; set; }
    }

    /// <summary>
    /// Heartbeat 응답 DTO
    /// </summary>
    public class HeartbeatResponse
    {
        [JsonPropertyName("ok")]
        public bool Ok { get; set; }

        [JsonPropertyName("remaining_seconds")]
        public int? RemainingSeconds { get; set; }

        [JsonPropertyName("total_remaining_seconds")]
        public int? TotalRemainingSeconds { get; set; }

        [JsonPropertyName("effective_remaining_seconds")]
        public int? EffectiveRemainingSeconds { get; set; }

        [JsonPropertyName("nominal_remaining_seconds")]
        public int? NominalRemainingSeconds { get; set; }

        [JsonPropertyName("deduction_multiplier")]
        public double? DeductionMultiplier { get; set; }

        [JsonPropertyName("time_multiplier")]
        public double? TimeMultiplier { get; set; }

        [JsonPropertyName("activity_multiplier")]
        public double? ActivityMultiplier { get; set; }

        [JsonPropertyName("isGaming")]
        public bool? IsGaming { get; set; }

        [JsonPropertyName("is_gaming")]
        public bool? IsGamingSnake { get; set; }

        [JsonIgnore]
        public int? ResolvedEffectiveRemainingSeconds =>
            EffectiveRemainingSeconds ?? TotalRemainingSeconds ?? RemainingSeconds;

        [JsonIgnore]
        public int? ResolvedNominalRemainingSeconds =>
            NominalRemainingSeconds ?? TotalRemainingSeconds ?? RemainingSeconds;

        [JsonIgnore]
        public bool? ResolvedIsGaming => IsGaming ?? IsGamingSnake;

        [JsonPropertyName("is_paused")]
        public bool? IsPaused { get; set; }

        [JsonPropertyName("isPaused")]
        public bool? IsPausedCamel { get; set; }

        [JsonIgnore]
        public bool? EffectiveIsPaused => IsPausedCamel ?? IsPaused;

        [JsonPropertyName("pause_remaining_count")]
        public int? PauseRemainingCount { get; set; }

        [JsonPropertyName("daily_pause_count")]
        public int? DailyPauseCount { get; set; }

        [JsonPropertyName("pause_elapsed_seconds")]
        public int? PauseElapsedSeconds { get; set; }

        [JsonPropertyName("pause_started_at")]
        public string? PauseStartedAt { get; set; }

        [JsonPropertyName("pause_started_at_ms")]
        public long? PauseStartedAtMs { get; set; }

        [JsonPropertyName("pause_alert_seconds")]
        public int? PauseAlertSeconds { get; set; }

        [JsonPropertyName("pause_alert_sent")]
        public bool? PauseAlertSent { get; set; }

        [JsonPropertyName("should_shutdown")]
        public bool ShouldShutdown { get; set; }

        [JsonPropertyName("allow_maintenance_exit")]
        public bool AllowMaintenanceExit { get; set; }

        [JsonPropertyName("pendingMessages")]
        public List<ChatMessageDto>? PendingMessages { get; set; }

        [JsonPropertyName("messages")]
        public List<ChatMessageDto>? Messages { get; set; }

        [JsonIgnore]
        public List<ChatMessageDto>? EffectiveMessages =>
            PendingMessages is { Count: > 0 } ? PendingMessages : Messages;
    }

    /// <summary>
    /// 서버 응답과 로컬 1초 보간 상태를 통합 관리하는 남은 시간 상태 모델
    /// </summary>
    public sealed class RemainingTimeState
    {
        public string? ClientName { get; set; }
        public string? LastBootedAt { get; set; }
        public double EffectiveRemainingSeconds { get; set; }
        public double NominalRemainingSeconds { get; set; }
        public double DeductionMultiplier { get; set; } = 1.0;
        public double TimeMultiplier { get; set; } = 1.0;
        public double ActivityMultiplier { get; set; } = 1.0;
        public bool IsGaming { get; set; }
        public bool IsPaused { get; set; }
        public bool ShouldShutdown { get; set; }

        public bool HasServerPauseState { get; set; }
        public int PauseRemainingCount { get; set; }
        public int DailyPauseCount { get; set; }
        public int PauseElapsedSeconds { get; set; }
        public string? PauseStartedAt { get; set; }
        public long? PauseStartedAtMs { get; set; }
        public int PauseAlertSeconds { get; set; }
        public bool PauseAlertSent { get; set; }

        [JsonIgnore]
        public int DisplayEffectiveSeconds => Math.Max(0, (int)Math.Floor(EffectiveRemainingSeconds));

        [JsonIgnore]
        public int DisplayNominalSeconds => Math.Max(0, (int)Math.Floor(NominalRemainingSeconds));

        [JsonIgnore]
        public int DisplayPauseElapsedSeconds => Math.Max(0, PauseElapsedSeconds);

        public static string FormatMinutesSeconds(int totalSeconds)
        {
            TimeSpan ts = TimeSpan.FromSeconds(Math.Max(totalSeconds, 0));
            return ts.TotalHours >= 1
                ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}"
                : $"{ts.Minutes:D2}:{ts.Seconds:D2}";
        }

        /// <summary>
        /// 종료 판단 기준: 서버의 should_shutdown 또는 nominal_remaining_seconds <= 0
        /// </summary>
        [JsonIgnore]
        public bool IsShutdownRequired => ShouldShutdown || NominalRemainingSeconds <= 0;

        public RemainingTimeState Clone() => (RemainingTimeState)MemberwiseClone();

        public static string FormatHoursMinutes(int totalSeconds)
        {
            TimeSpan ts = TimeSpan.FromSeconds(Math.Max(totalSeconds, 0));
            return $"{(int)ts.TotalHours}시간 {ts.Minutes}분";
        }

        public static string FormatMultiplier(double multiplier)
        {
            double normalized = multiplier < 0 ? 0 : multiplier;
            return $"{normalized.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)}배속";
        }

        public string FormatMultiplierBadge()
        {
            string gamingLabel = IsGaming ? "게임중" : "비게임";
            return $"{FormatMultiplier(DeductionMultiplier)} · {gamingLabel}";
        }

        public string FormatTrayTooltip()
        {
            string effectiveText = FormatHoursMinutes(DisplayEffectiveSeconds);
            string nominalText = FormatHoursMinutes(DisplayNominalSeconds);
            string badge = FormatMultiplierBadge();
            return IsPaused
                ? $"일시정지 · 실질 {effectiveText} (남은 {nominalText})"
                : $"실질 {effectiveText} (남은 {nominalText}) · {badge}";
        }
    }

    /// <summary>
    /// 서버의 게임 프로세스 목록 응답 (GET /api/client/games)
    /// </summary>
    public class GameListResponse
    {
        [JsonPropertyName("games")]
        public List<GameProcessRule> Games { get; set; } = new();
    }

    public class GameProcessRule
    {
        [JsonPropertyName("process_name")]
        public string ProcessName { get; set; } = string.Empty;

        [JsonPropertyName("display_name")]
        public string? DisplayName { get; set; }

        [JsonPropertyName("high_cpu_threshold")]
        public double? HighCpuThreshold { get; set; }

        [JsonPropertyName("high_gpu_threshold")]
        public double? HighGpuThreshold { get; set; }

        [JsonPropertyName("high_memory_mb_threshold")]
        public double? HighMemoryMbThreshold { get; set; }
    }

    /// <summary>
    /// 일시정지/재개 요청 (POST /api/client/pause, POST /api/client/resume)
    /// </summary>
    public class PauseApiRequest
    {
        [JsonPropertyName("macAddress")]
        public string MacAddress { get; set; } = string.Empty;
    }

    /// <summary>
    /// 일시정지/재개 응답 (POST /api/client/pause, POST /api/client/resume)
    /// </summary>
    public class PauseApiResponse
    {
        [JsonPropertyName("ok")]
        public bool Ok { get; set; }

        [JsonPropertyName("already_paused")]
        public bool AlreadyPaused { get; set; }

        [JsonPropertyName("code")]
        public string? Code { get; set; }

        [JsonPropertyName("error")]
        public string? Error { get; set; }

        [JsonPropertyName("message")]
        public string? Message { get; set; }

        [JsonPropertyName("remaining_seconds")]
        public int? RemainingSeconds { get; set; }

        [JsonPropertyName("total_remaining_seconds")]
        public int? TotalRemainingSeconds { get; set; }

        [JsonPropertyName("effective_remaining_seconds")]
        public int? EffectiveRemainingSeconds { get; set; }

        [JsonPropertyName("nominal_remaining_seconds")]
        public int? NominalRemainingSeconds { get; set; }

        [JsonPropertyName("deduction_multiplier")]
        public double? DeductionMultiplier { get; set; }

        [JsonPropertyName("time_multiplier")]
        public double? TimeMultiplier { get; set; }

        [JsonPropertyName("activity_multiplier")]
        public double? ActivityMultiplier { get; set; }

        [JsonPropertyName("isGaming")]
        public bool? IsGaming { get; set; }

        [JsonPropertyName("is_gaming")]
        public bool? IsGamingSnake { get; set; }

        [JsonPropertyName("is_paused")]
        public bool? IsPaused { get; set; }

        [JsonPropertyName("isPaused")]
        public bool? IsPausedCamel { get; set; }

        [JsonPropertyName("pause_remaining_count")]
        public int? PauseRemainingCount { get; set; }

        [JsonPropertyName("daily_pause_count")]
        public int? DailyPauseCount { get; set; }

        [JsonPropertyName("pause_elapsed_seconds")]
        public int? PauseElapsedSeconds { get; set; }

        [JsonPropertyName("pause_started_at")]
        public string? PauseStartedAt { get; set; }

        [JsonPropertyName("pause_started_at_ms")]
        public long? PauseStartedAtMs { get; set; }

        [JsonPropertyName("pause_alert_seconds")]
        public int? PauseAlertSeconds { get; set; }

        [JsonPropertyName("pause_alert_sent")]
        public bool? PauseAlertSent { get; set; }

        [JsonPropertyName("should_shutdown")]
        public bool? ShouldShutdown { get; set; }

        [JsonIgnore]
        public bool? EffectiveIsPaused => IsPausedCamel ?? IsPaused;

        [JsonIgnore]
        public int? ResolvedEffectiveRemainingSeconds =>
            EffectiveRemainingSeconds ?? TotalRemainingSeconds ?? RemainingSeconds;

        [JsonIgnore]
        public int? ResolvedNominalRemainingSeconds =>
            NominalRemainingSeconds ?? TotalRemainingSeconds ?? RemainingSeconds;

        [JsonIgnore]
        public bool? ResolvedIsGaming => IsGaming ?? IsGamingSnake;

        [JsonIgnore]
        public string? ResolvedErrorMessage =>
            !string.IsNullOrWhiteSpace(Error) ? Error :
            !string.IsNullOrWhiteSpace(Message) ? Message : null;
    }

    /// <summary>
    /// 일시정지/재개 API 호출 결과 (UI 피드백용)
    /// </summary>
    public sealed class PauseActionResult
    {
        public bool Ok { get; set; }
        public int? StatusCode { get; set; }
        public bool AlreadyPaused { get; set; }
        public string? Code { get; set; }
        public string? ErrorMessage { get; set; }
        public bool IsQuotaExhausted =>
            StatusCode == 409 ||
            string.Equals(Code, "pause_quota_exhausted", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 클라이언트 -> 서버 메시지 전송 (POST /api/client/message)
    /// </summary>
    public class ChatMessageRequest
    {
        [JsonPropertyName("macAddress")]
        public string MacAddress { get; set; } = string.Empty;

        [JsonPropertyName("message")]
        public string Message { get; set; } = string.Empty;

        [JsonPropertyName("senderName")]
        public string? SenderName { get; set; }
    }

    /// <summary>
    /// 양방향 채팅 메시지 항목
    /// </summary>
    public class ChatMessageDto
    {
        [JsonPropertyName("id")]
        [JsonConverter(typeof(FlexibleStringConverter))]
        public string? Id { get; set; }

        [JsonPropertyName("direction")]
        public string? Direction { get; set; }

        [JsonPropertyName("sender")]
        public string? Sender { get; set; } = "admin";

        [JsonPropertyName("text")]
        public string? Text { get; set; }

        [JsonPropertyName("content")]
        public string? Content { get; set; }

        [JsonPropertyName("target")]
        public string? Target { get; set; }

        [JsonPropertyName("timestamp")]
        public string? Timestamp { get; set; }

        [JsonPropertyName("created_at")]
        public string? CreatedAt { get; set; }

        [JsonIgnore]
        public string DisplayText => !string.IsNullOrEmpty(Text) ? Text : (Content ?? string.Empty);

        [JsonIgnore]
        public string? DisplayTimestamp => !string.IsNullOrWhiteSpace(Timestamp) ? Timestamp : CreatedAt;

        [JsonIgnore]
        public bool IsFromClient =>
            string.Equals(Sender, "client", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Direction, "client_to_admin", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Direction, "outbound", StringComparison.OrdinalIgnoreCase);

        [JsonIgnore]
        public bool SendFailed { get; set; }
    }

    /// <summary>
    /// 대기 메시지 목록 조회 응답 (GET /api/client/messages/pending?mac={mac})
    /// </summary>
    public class ChatMessagesResponse
    {
        [JsonPropertyName("ok")]
        public bool Ok { get; set; }

        [JsonPropertyName("pendingMessages")]
        public List<ChatMessageDto>? PendingMessages { get; set; }

        [JsonPropertyName("messages")]
        public List<ChatMessageDto>? Messages { get; set; }

        [JsonIgnore]
        public List<ChatMessageDto>? EffectiveMessages =>
            PendingMessages is { Count: > 0 } ? PendingMessages : Messages;
    }

    /// <summary>
    /// 유지보수용 종료 승인 검증 요청 (POST /api/client/maintenance-exit)
    /// </summary>
    public class MaintenanceExitRequest
    {
        [JsonPropertyName("macAddress")]
        public string MacAddress { get; set; } = string.Empty;

        [JsonPropertyName("code")]
        public string Code { get; set; } = string.Empty;
    }

    public class MaintenanceExitResponse
    {
        [JsonPropertyName("ok")]
        public bool Ok { get; set; }

        [JsonPropertyName("message")]
        public string? Message { get; set; }
    }

    /// <summary>
    /// 유지보수 종료 검증 결과 (HTTP 상태 코드, 서버 메시지, Retry-After 포함)
    /// </summary>
    public sealed class MaintenanceExitVerifyResult
    {
        public bool Ok { get; set; }
        public int? StatusCode { get; set; }
        public string? Message { get; set; }
        public int? RetryAfterSeconds { get; set; }
        public bool IsRateLimited => StatusCode == 429;
    }

    /// <summary>
    /// TOTP 시크릿 동기화 응답 (GET /api/client/maintenance-totp)
    /// </summary>
    public class MaintenanceTotpResponse
    {
        [JsonPropertyName("ok")]
        public bool Ok { get; set; }

        [JsonPropertyName("totp_secret")]
        public string? TotpSecret { get; set; }

        [JsonPropertyName("totpSecret")]
        public string? TotpSecretCamel { get; set; }

        [JsonPropertyName("secret")]
        public string? Secret { get; set; }

        [JsonPropertyName("message")]
        public string? Message { get; set; }

        [JsonIgnore]
        public string? ResolvedSecret =>
            !string.IsNullOrWhiteSpace(TotpSecret) ? TotpSecret :
            !string.IsNullOrWhiteSpace(TotpSecretCamel) ? TotpSecretCamel :
            !string.IsNullOrWhiteSpace(Secret) ? Secret : null;
    }

    /// <summary>
    /// Unpackaged 앱 로컬 설정 모델 (%LOCALAPPDATA%\PCControlClient\settings.json)
    /// </summary>
    public class ClientSettings
    {
        [JsonPropertyName("base_api_url")]
        public string BaseApiUrl { get; set; } = "http://localhost:3000";

        [JsonPropertyName("last_discovered_url")]
        public string? LastDiscoveredUrl { get; set; }

        [JsonPropertyName("enable_30min")]
        public bool Enable30Min { get; set; } = true;

        [JsonPropertyName("enable_15min")]
        public bool Enable15Min { get; set; } = false;

        [JsonPropertyName("enable_10min")]
        public bool Enable10Min { get; set; } = true;

        [JsonPropertyName("enable_5min")]
        public bool Enable5Min { get; set; } = false;

        [JsonPropertyName("volume_percent")]
        public int VolumePercent { get; set; } = 80;

        [JsonPropertyName("discovery_udp_port")]
        public int DiscoveryUdpPort { get; set; } = 41234;

        [JsonPropertyName("heartbeat_interval_seconds")]
        public int HeartbeatIntervalSeconds { get; set; } = 15;

        [JsonPropertyName("last_message_id")]
        public long LastMessageId { get; set; } = 0;

        [JsonPropertyName("auto_start_enabled")]
        public bool AutoStartEnabled { get; set; } = true;

        [JsonPropertyName("server_url_locked")]
        public bool ServerUrlLocked { get; set; } = false;

        [JsonPropertyName("initial_server_configured")]
        public bool InitialServerConfigured { get; set; } = false;

        [JsonPropertyName("trusted_server_id")]
        public string? TrustedServerId { get; set; }

        [JsonPropertyName("discovery_secret")]
        public string? DiscoverySecret { get; set; }

        [JsonPropertyName("discovery_public_key_pem")]
        public string? DiscoveryPublicKeyPem { get; set; }

        [JsonPropertyName("discovery_public_key_fingerprint")]
        public string? DiscoveryPublicKeyFingerprint { get; set; }

        [JsonPropertyName("paired_pc_id")]
        public int? PairedPcId { get; set; }

        [JsonPropertyName("paired_pc_name")]
        public string? PairedPcName { get; set; }

        [JsonPropertyName("totp_secret")]
        public string? TotpSecret { get; set; }

        [JsonPropertyName("client_api_token")]
        public string? ClientApiToken { get; set; }
    }

    /// <summary>
    /// 강제종료 후 재시작 시 UI 깜박임 방지 및 상태 연속성 유지를 위한 직전 상태 스냅샷
    /// (%LOCALAPPDATA%\PCControlClient\last_state.json)
    /// </summary>
    public class PersistedClientState
    {
        [JsonPropertyName("time_state")]
        public RemainingTimeState TimeState { get; set; } = new();

        [JsonPropertyName("detected_games")]
        public List<string> DetectedGames { get; set; } = new();

        [JsonPropertyName("saved_at_utc")]
        public DateTimeOffset SavedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    }
}

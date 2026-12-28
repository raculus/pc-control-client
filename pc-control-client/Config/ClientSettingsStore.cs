using pc_control_client.Native;
using System;
using System.IO;
using System.Text;
using System.Text.Json;

namespace pc_control_client.Config
{
    /// <summary>
    /// Unpackaged 앱용 로컬 설정 저장소 (%LOCALAPPDATA%\PCControlClient\settings.json).
    /// api_token 등 민감 자격 증명은 관리자 전용 경로(%ProgramData%\PCControlClient\credentials.dat)에
    /// Windows DPAPI(LocalMachine) + SYSTEM/Administrators 전용 ACL로 분리 저장합니다.
    /// </summary>
    public static class ClientSettingsStore
    {
        private static readonly object _lock = new();

        public static string AppDataDirectory { get; } = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PCControlClient"
        );

        public static string AdminDataDirectory { get; } = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "PCControlClient"
        );

        public static string AdminCredentialsFilePath => Path.Combine(AdminDataDirectory, "credentials.dat");

        public static string SettingsFilePath => Path.Combine(AppDataDirectory, "settings.json");

        public static string LastStateFilePath => Path.Combine(AppDataDirectory, "last_state.json");

        public static string MaintenanceExitFlagPath => Path.Combine(AppDataDirectory, "maintenance.exit");

        /// <summary>
        /// 현재 프로세스가 관리자 전용 자격 증명 저장소를 정상적으로 사용 중인지 여부
        /// </summary>
        public static bool HasAdminCredentialsFile
        {
            get
            {
                try
                {
                    return File.Exists(AdminCredentialsFilePath);
                }
                catch
                {
                    return false;
                }
            }
        }

        /// <summary>
        /// 관리자 전용 경로(%ProgramData%\PCControlClient\credentials.dat)에서
        /// DPAPI로 암호화된 보안 자격 증명을 복호화하여 로드합니다.
        /// </summary>
        public static SecureClientCredentials? LoadSecureCredentials()
        {
            try
            {
                lock (_lock)
                {
                    return LoadSecureCredentialsInternal();
                }
            }
            catch (UnauthorizedAccessException)
            {
                SimpleLogger.Log("[Security] 관리자 전용 자격 증명 파일에 접근 권한이 없습니다 (일반 사용자 실행).");
                return null;
            }
            catch (Exception ex)
            {
                SimpleLogger.LogError("[Security] 관리자 전용 자격 증명 로드 실패", ex);
                return null;
            }
        }

        private static SecureClientCredentials? LoadSecureCredentialsInternal()
        {
            if (!File.Exists(AdminCredentialsFilePath))
            {
                return null;
            }

            byte[] encrypted = File.ReadAllBytes(AdminCredentialsFilePath);
            if (encrypted.Length == 0)
            {
                return null;
            }

            byte[]? decrypted = DpapiHelper.UnprotectBytes(encrypted);
            if (decrypted == null)
            {
                SimpleLogger.LogError("[Security] 관리자 전용 자격 증명 DPAPI 복호화에 실패했습니다.");
                return null;
            }

            try
            {
                string json = Encoding.UTF8.GetString(decrypted);
                return JsonSerializer.Deserialize(json, AppJsonContext.Default.SecureClientCredentials);
            }
            finally
            {
                Array.Clear(decrypted, 0, decrypted.Length);
            }
        }

        /// <summary>
        /// 보안 자격 증명(api_token, public_key 등)을 관리자 전용 경로(%ProgramData%\PCControlClient\credentials.dat)에
        /// Windows DPAPI(LocalMachine) + SYSTEM/Administrators 전용 ACL로 저장합니다.
        /// </summary>
        public static bool SaveSecureCredentials(SecureClientCredentials credentials)
        {
            try
            {
                lock (_lock)
                {
                    return SaveSecureCredentialsInternal(credentials);
                }
            }
            catch (UnauthorizedAccessException ex)
            {
                SimpleLogger.Log($"[Security] 관리자 전용 경로 저장 권한 부족 (폴백 저장 필요): {ex.Message}");
                return false;
            }
            catch (Exception ex)
            {
                SimpleLogger.LogError("[Security] 관리자 전용 자격 증명 저장 실패", ex);
                return false;
            }
        }

        private static bool SaveSecureCredentialsInternal(SecureClientCredentials credentials)
        {
            if (!Directory.Exists(AdminDataDirectory))
            {
                Directory.CreateDirectory(AdminDataDirectory);
            }

            // 디렉터리 자체를 SYSTEM + Administrators 전용으로 보호
            DpapiHelper.RestrictDirectoryToAdminsOnly(AdminDataDirectory);

            string json = JsonSerializer.Serialize(credentials, AppJsonContext.Default.SecureClientCredentials);
            byte[] plainBytes = Encoding.UTF8.GetBytes(json);
            byte[] encryptedBytes;
            try
            {
                encryptedBytes = DpapiHelper.ProtectBytes(plainBytes, useLocalMachine: true);
            }
            finally
            {
                Array.Clear(plainBytes, 0, plainBytes.Length);
            }

            string tempPath = AdminCredentialsFilePath + ".tmp";
            File.WriteAllBytes(tempPath, encryptedBytes);
            bool tempRestricted = DpapiHelper.RestrictFileToAdminsOnly(tempPath);
            File.Move(tempPath, AdminCredentialsFilePath, overwrite: true);
            bool finalRestricted = DpapiHelper.RestrictFileToAdminsOnly(AdminCredentialsFilePath);

            if (!tempRestricted && !finalRestricted)
            {
                SimpleLogger.Log("[Security] 경고: credentials.dat에 관리자 전용 ACL을 적용하지 못했습니다.");
            }
            else
            {
                SimpleLogger.Log("[Security] 자격 증명을 관리자 전용 경로에 DPAPI(LocalMachine) + Administrators/SYSTEM ACL로 저장했습니다.");
            }

            return true;
        }

        /// <summary>
        /// 관리자 전용 자격 증명 파일(%ProgramData%\PCControlClient\credentials.dat)을 삭제합니다.
        /// </summary>
        public static bool DeleteSecureCredentials()
        {
            try
            {
                lock (_lock)
                {
                    if (!File.Exists(AdminCredentialsFilePath))
                    {
                        return true;
                    }

                    File.Delete(AdminCredentialsFilePath);
                    SimpleLogger.Log("[Security] 관리자 전용 자격 증명 파일을 삭제했습니다.");
                    return true;
                }
            }
            catch (UnauthorizedAccessException ex)
            {
                SimpleLogger.Log($"[Security] 관리자 전용 자격 증명 파일 삭제 권한 부족: {ex.Message}");
                return false;
            }
            catch (Exception ex)
            {
                SimpleLogger.LogError("[Security] 관리자 전용 자격 증명 파일 삭제 실패", ex);
                return false;
            }
        }

        public static ClientSettings Load()
        {
            try
            {
                lock (_lock)
                {
                    if (!Directory.Exists(AppDataDirectory))
                    {
                        Directory.CreateDirectory(AppDataDirectory);
                    }

                    ClientSettings settings = new();
                    bool hasSettingsFile = File.Exists(SettingsFilePath);
                    bool needsMigration = false;
                    bool hadLegacyTotpSecret = false;

                    if (hasSettingsFile)
                    {
                        string json = File.ReadAllText(SettingsFilePath);
                        var loaded = JsonSerializer.Deserialize(json, AppJsonContext.Default.ClientSettings);
                        if (loaded != null)
                        {
                            settings = loaded;
                            needsMigration =
                                !string.IsNullOrEmpty(settings.TotpSecret) ||
                                (!string.IsNullOrEmpty(settings.DiscoverySecret) && !DpapiHelper.IsProtected(settings.DiscoverySecret)) ||
                                (!string.IsNullOrEmpty(settings.ClientApiToken) && !DpapiHelper.IsProtected(settings.ClientApiToken));

                            hadLegacyTotpSecret = !string.IsNullOrWhiteSpace(settings.TotpSecret);
                            if (hadLegacyTotpSecret)
                            {
                                // TOTP 오프라인 시크릿 동기화 제거에 따라 로컬 저장값 폐기
                                settings.TotpSecret = null;
                                SimpleLogger.Log("[Security] 더 이상 사용하지 않는 로컬 totp_secret을 정리했습니다.");
                            }

                            if (DpapiHelper.IsProtected(settings.DiscoverySecret))
                            {
                                string? decrypted = DpapiHelper.UnprotectFromString(settings.DiscoverySecret);
                                if (decrypted == null)
                                {
                                    SimpleLogger.LogError("[Security] 저장된 Discovery 시크릿 DPAPI 복호화에 실패했습니다.");
                                }
                                settings.DiscoverySecret = decrypted;
                            }

                            if (DpapiHelper.IsProtected(settings.ClientApiToken))
                            {
                                string? decrypted = DpapiHelper.UnprotectFromString(settings.ClientApiToken);
                                if (decrypted == null)
                                {
                                    SimpleLogger.LogError("[Security] 저장된 CLIENT_API_TOKEN DPAPI 복호화에 실패했습니다.");
                                }
                                settings.ClientApiToken = decrypted;
                            }
                        }
                    }

                    // 관리자 전용 자격 증명 저장소 우선 적용 (api_token 및 핀닝된 공개키)
                    SecureClientCredentials? adminCreds = null;
                    try
                    {
                        adminCreds = LoadSecureCredentialsInternal();
                    }
                    catch (UnauthorizedAccessException)
                    {
                        SimpleLogger.Log("[Security] 관리자 전용 자격 증명 파일에 접근 권한이 없습니다 (일반 사용자 실행).");
                    }
                    catch (Exception secEx)
                    {
                        SimpleLogger.LogError("[Security] 관리자 전용 자격 증명 로드 실패", secEx);
                    }

                    if (adminCreds != null)
                    {
                        if (!string.IsNullOrWhiteSpace(adminCreds.ApiToken))
                        {
                            // settings.json에 남아있는 레거시 토큰이 있으면 제거 대상
                            if (!string.IsNullOrEmpty(settings.ClientApiToken))
                            {
                                needsMigration = true;
                            }
                            settings.ClientApiToken = adminCreds.ApiToken.Trim();
                        }

                        if (!string.IsNullOrWhiteSpace(adminCreds.PublicKey))
                        {
                            settings.DiscoveryPublicKeyPem = adminCreds.PublicKey.Trim();
                        }

                        if (!string.IsNullOrWhiteSpace(adminCreds.PublicKeyFingerprint))
                        {
                            settings.DiscoveryPublicKeyFingerprint = adminCreds.PublicKeyFingerprint.Trim();
                        }

                        if (!string.IsNullOrWhiteSpace(adminCreds.ServerId))
                        {
                            settings.TrustedServerId = adminCreds.ServerId.Trim();
                        }

                        if (adminCreds.PcId.HasValue)
                        {
                            settings.PairedPcId = adminCreds.PcId;
                        }

                        if (!string.IsNullOrWhiteSpace(adminCreds.PcName))
                        {
                            settings.PairedPcName = adminCreds.PcName.Trim();
                        }
                    }
                    else if (!string.IsNullOrWhiteSpace(settings.ClientApiToken))
                    {
                        // 레거시 settings.json에 있던 토큰을 관리자 전용 경로로 마이그레이션 시도
                        try
                        {
                            bool migrated = SaveSecureCredentialsInternal(new SecureClientCredentials
                            {
                                ApiToken = settings.ClientApiToken.Trim(),
                                PcId = settings.PairedPcId,
                                PcName = settings.PairedPcName,
                                ServerId = settings.TrustedServerId,
                                PublicKey = settings.DiscoveryPublicKeyPem,
                                PublicKeyFingerprint = settings.DiscoveryPublicKeyFingerprint,
                                PairedAtUtc = DateTimeOffset.UtcNow
                            });

                            if (migrated)
                            {
                                needsMigration = true;
                                SimpleLogger.Log("[Security] 기존 settings.json의 API 토큰을 관리자 전용 경로로 마이그레이션했습니다.");
                            }
                        }
                        catch (UnauthorizedAccessException)
                        {
                            SimpleLogger.Log("[Security] 비관리자 권한 실행 중이므로 기존 DPAPI(CurrentUser) 저장소에서 토큰을 유지합니다.");
                        }
                    }

                    if (!settings.InitialServerConfigured &&
                        (settings.ServerUrlLocked ||
                         !string.IsNullOrWhiteSpace(settings.TrustedServerId) ||
                         hadLegacyTotpSecret))
                    {
                        settings.InitialServerConfigured = true;
                        needsMigration = true;
                    }

                    if (needsMigration)
                    {
                        SaveInternal(settings);
                        SimpleLogger.Log("[Security] 로컬 설정 보안 형식을 최신 스펙으로 마이그레이션했습니다.");
                    }

                    return settings;
                }
            }
            catch (Exception ex)
            {
                SimpleLogger.LogError("설정 파일 로드 실패, 기본값 사용", ex);
            }

            return new ClientSettings();
        }

        public static void Save(ClientSettings settings)
        {
            try
            {
                lock (_lock)
                {
                    SaveInternal(settings);
                }
            }
            catch (Exception ex)
            {
                SimpleLogger.LogError("설정 파일 저장 실패", ex);
            }
        }

        private static void SaveInternal(ClientSettings settings)
        {
            if (!Directory.Exists(AppDataDirectory))
            {
                Directory.CreateDirectory(AppDataDirectory);
            }

            // 관리자 전용 자격 증명 파일에 토큰이 보관되어 있으면 사용자 소유 settings.json에는 토큰을 기록하지 않음
            bool tokenInAdminStore = HasAdminCredentialsFile;

            var toPersist = new ClientSettings
            {
                BaseApiUrl = settings.BaseApiUrl,
                LastDiscoveredUrl = settings.LastDiscoveredUrl,
                Enable30Min = settings.Enable30Min,
                Enable15Min = settings.Enable15Min,
                Enable10Min = settings.Enable10Min,
                Enable5Min = settings.Enable5Min,
                VolumePercent = settings.VolumePercent,
                DiscoveryUdpPort = settings.DiscoveryUdpPort,
                HeartbeatIntervalSeconds = settings.HeartbeatIntervalSeconds,
                LastMessageId = settings.LastMessageId,
                AutoStartEnabled = settings.AutoStartEnabled,
                ServerUrlLocked = settings.ServerUrlLocked,
                InitialServerConfigured = settings.InitialServerConfigured,
                TrustedServerId = settings.TrustedServerId,
                DiscoverySecret = DpapiHelper.ProtectToString(settings.DiscoverySecret),
                DiscoveryPublicKeyPem = string.IsNullOrWhiteSpace(settings.DiscoveryPublicKeyPem)
                    ? null
                    : settings.DiscoveryPublicKeyPem.Trim(),
                DiscoveryPublicKeyFingerprint = string.IsNullOrWhiteSpace(settings.DiscoveryPublicKeyFingerprint)
                    ? null
                    : settings.DiscoveryPublicKeyFingerprint.Trim(),
                PairedPcId = settings.PairedPcId,
                PairedPcName = string.IsNullOrWhiteSpace(settings.PairedPcName)
                    ? null
                    : settings.PairedPcName.Trim(),
                TotpSecret = null,
                ClientApiToken = tokenInAdminStore ? null : DpapiHelper.ProtectToString(settings.ClientApiToken)
            };

            string json = JsonSerializer.Serialize(toPersist, AppJsonContext.Default.ClientSettings);
            string tempPath = SettingsFilePath + ".tmp";
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, SettingsFilePath, overwrite: true);
            DpapiHelper.RestrictFileToCurrentUser(SettingsFilePath);
        }

        public static PersistedClientState? LoadLastState()
        {
            try
            {
                lock (_lock)
                {
                    if (!File.Exists(LastStateFilePath))
                    {
                        return null;
                    }

                    string json = File.ReadAllText(LastStateFilePath);
                    return JsonSerializer.Deserialize(json, AppJsonContext.Default.PersistedClientState);
                }
            }
            catch (Exception ex)
            {
                SimpleLogger.LogError("직전 상태 파일 로드 실패", ex);
                return null;
            }
        }

        public static void SaveLastState(PersistedClientState state)
        {
            try
            {
                lock (_lock)
                {
                    if (!Directory.Exists(AppDataDirectory))
                    {
                        Directory.CreateDirectory(AppDataDirectory);
                    }

                    string json = JsonSerializer.Serialize(state, AppJsonContext.Default.PersistedClientState);
                    string tempPath = LastStateFilePath + ".tmp";
                    File.WriteAllText(tempPath, json);
                    File.Move(tempPath, LastStateFilePath, overwrite: true);
                }
            }
            catch (Exception ex)
            {
                SimpleLogger.LogError("직전 상태 파일 저장 실패", ex);
            }
        }

        public static void DeleteLastState()
        {
            try
            {
                lock (_lock)
                {
                    if (File.Exists(LastStateFilePath))
                    {
                        File.Delete(LastStateFilePath);
                    }
                }
            }
            catch (Exception ex)
            {
                SimpleLogger.LogError("직전 상태 파일 삭제 실패", ex);
            }
        }
    }
}

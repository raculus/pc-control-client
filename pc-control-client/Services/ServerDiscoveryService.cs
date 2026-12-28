using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace pc_control_client.Services
{
    public sealed class DiscoveryResult
    {
        public string Url { get; set; } = string.Empty;
        public string? ServerId { get; set; }
        public bool Verified { get; set; }
    }

    /// <summary>
    /// UDP Broadcast 기반 로컬 네트워크 서버 자동 탐색 서비스.
    /// Nonce 검증, Ed25519 공개키 서명 검증(선택적 레거시 HMAC-SHA256 호환), http/https 스킴 제한으로
    /// 위조된 UDP 응답에 의한 서버 주소 하이재킹을 방지합니다.
    /// </summary>
    public class ServerDiscoveryService
    {
        private readonly int _udpPort;

        public ServerDiscoveryService(int udpPort = 41234)
        {
            _udpPort = udpPort;
        }

        public async Task<DiscoveryResult?> DiscoverServerAsync(
            string mac,
            string? cachedUrl = null,
            int timeoutMs = 2500,
            bool requireTrustedServer = false,
            string? expectedServerId = null,
            string? expectedPublicKeyPem = null,
            string? expectedDiscoverySecret = null,
            CancellationToken ct = default)
        {
            bool hasPublicKey = !string.IsNullOrWhiteSpace(expectedPublicKeyPem);
            bool hasLegacySecret = !string.IsNullOrWhiteSpace(expectedDiscoverySecret);

            if (requireTrustedServer && !hasPublicKey && !hasLegacySecret)
            {
                SimpleLogger.Log("[Discovery] 서버 주소가 잠금 상태이며 Ed25519 공개키(또는 레거시 DISCOVERY_SECRET)가 없어 미검증 UDP 자동 탐색을 건너뜁니다.");
                return BuildFallbackResult(cachedUrl);
            }

            try
            {
                using var udp = new UdpClient(0);
                udp.EnableBroadcast = true;
                udp.Client.ReceiveTimeout = timeoutMs;

                string nonce = Ed25519Verifier.GenerateNonce();
                if (!Ed25519Verifier.IsValidNonce(nonce))
                {
                    throw new InvalidOperationException("생성된 Discovery nonce가 규격에 맞지 않습니다.");
                }

                var request = new UdpDiscoveryRequest
                {
                    Type = "PC_CONTROL_DISCOVER",
                    Mac = mac,
                    ClientVersion = "2.0.0",
                    Nonce = nonce
                };

                string json = JsonSerializer.Serialize(request, AppJsonContext.Default.UdpDiscoveryRequest);
                byte[] payload = Encoding.UTF8.GetBytes(json);

                var targets = GetBroadcastAddresses();
                foreach (var targetIp in targets)
                {
                    try
                    {
                        var endpoint = new IPEndPoint(targetIp, _udpPort);
                        await udp.SendAsync(payload, payload.Length, endpoint);
                        SimpleLogger.Log($"[Discovery] UDP Broadcast 전송: {endpoint}");
                    }
                    catch (Exception sendEx)
                    {
                        SimpleLogger.Log($"[Discovery] 브로드캐스트 전송 생략 ({targetIp}): {sendEx.Message}");
                    }
                }

                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(timeoutMs);

                while (!cts.IsCancellationRequested)
                {
                    UdpReceiveResult result = await udp.ReceiveAsync(cts.Token);
                    string responseText = Encoding.UTF8.GetString(result.Buffer);

                    try
                    {
                        var response = JsonSerializer.Deserialize(responseText, AppJsonContext.Default.UdpDiscoveryResponse);
                        if (response == null)
                        {
                            continue;
                        }

                        // 엄격한 타입 검사: PC_CONTROL_SERVER만 허용
                        if (!string.Equals(response.Type, "PC_CONTROL_SERVER", StringComparison.OrdinalIgnoreCase))
                        {
                            SimpleLogger.Log($"[Discovery] 비정상 응답 타입 무시 ({result.RemoteEndPoint}): {response.Type}");
                            continue;
                        }

                        // nonce가 누락되거나 요청값과 다르면 무조건 거부 (재전송 공격 방지)
                        if (string.IsNullOrWhiteSpace(response.Nonce) || !TotpService.FixedTimeEquals(response.Nonce, nonce))
                        {
                            SimpleLogger.Log($"[Discovery] Nonce 누락 또는 불일치 응답 무시 ({result.RemoteEndPoint})");
                            continue;
                        }

                        bool verified = VerifyResponseIdentity(
                            response,
                            nonce,
                            requireTrustedServer,
                            expectedServerId,
                            expectedPublicKeyPem,
                            expectedDiscoverySecret,
                            out string rejectReason);

                        if (!verified)
                        {
                            SimpleLogger.Log($"[Discovery] 신뢰할 수 없는 응답 거부 ({result.RemoteEndPoint}): {rejectReason}");
                            continue;
                        }

                        string? discoveredUrl = ResolveDiscoveredUrl(response, result.RemoteEndPoint.Address);
                        if (string.IsNullOrWhiteSpace(discoveredUrl))
                        {
                            SimpleLogger.Log($"[Discovery] 유효하지 않은 URL 스킴/형식 무시 ({result.RemoteEndPoint})");
                            continue;
                        }

                        bool cryptoVerified = hasPublicKey || hasLegacySecret;
                        SimpleLogger.Log($"[Discovery] 서버 탐색 성공: {discoveredUrl} (응답원: {result.RemoteEndPoint}, server_id={response.ServerId}, alg={response.SignatureAlg}, 검증={cryptoVerified})");
                        return new DiscoveryResult
                        {
                            Url = discoveredUrl,
                            ServerId = response.ServerId,
                            Verified = cryptoVerified
                        };
                    }
                    catch (JsonException)
                    {
                        // 알 수 없는 UDP 응답 무시
                    }
                }
            }
            catch (OperationCanceledException)
            {
                SimpleLogger.Log("[Discovery] UDP 탐색 타임아웃");
            }
            catch (Exception ex)
            {
                SimpleLogger.LogError("[Discovery] UDP 탐색 중 오류", ex);
            }

            return BuildFallbackResult(cachedUrl);
        }

        public static bool VerifyResponseIdentity(
            UdpDiscoveryResponse response,
            string expectedNonce,
            bool requireTrustedServer,
            string? expectedServerId,
            string? expectedPublicKeyPem,
            string? expectedDiscoverySecret,
            out string rejectReason)
        {
            rejectReason = string.Empty;

            if (!Ed25519Verifier.IsValidNonce(expectedNonce))
            {
                rejectReason = "요청 nonce 형식 오류";
                return false;
            }

            // 1. 응답 nonce가 보낸 요청 nonce와 반드시 일치해야 함
            if (string.IsNullOrWhiteSpace(response.Nonce) || !TotpService.FixedTimeEquals(response.Nonce, expectedNonce))
            {
                rejectReason = "nonce 누락 또는 불일치";
                return false;
            }

            string payload = Ed25519Verifier.BuildDiscoverySignaturePayload(
                expectedNonce,
                response.ServerId,
                response.Host,
                response.RawPort,
                response.BaseUrl);

            string? alg = response.SignatureAlg?.Trim();
            bool hasPublicKey = !string.IsNullOrWhiteSpace(expectedPublicKeyPem);
            bool hasLegacySecret = !string.IsNullOrWhiteSpace(expectedDiscoverySecret);

            // 2. Ed25519 공개키 서명 검증 (기본 권장 방식)
            if (string.Equals(alg, "ed25519", StringComparison.OrdinalIgnoreCase))
            {
                if (!hasPublicKey)
                {
                    rejectReason = "Ed25519 공개키가 설정되지 않아 서명을 검증할 수 없습니다.";
                    return false;
                }

                if (string.IsNullOrWhiteSpace(response.Signature))
                {
                    rejectReason = "Ed25519 서명 누락";
                    return false;
                }

                if (!Ed25519Verifier.TryParseSpkiPublicKeyPem(expectedPublicKeyPem, out _))
                {
                    rejectReason = "설정된 Ed25519 공개키 PEM 형식이 올바르지 않습니다.";
                    return false;
                }

                if (!string.IsNullOrWhiteSpace(response.PublicKeyFingerprint))
                {
                    string expectedFingerprint = Ed25519Verifier.ComputePublicKeyFingerprint(expectedPublicKeyPem!);
                    if (!TotpService.FixedTimeEquals(response.PublicKeyFingerprint.Trim().ToLowerInvariant(), expectedFingerprint))
                    {
                        rejectReason = $"공개키 fingerprint 불일치 (기대: {expectedFingerprint}, 수신: {response.PublicKeyFingerprint})";
                        return false;
                    }
                }

                if (!Ed25519Verifier.VerifyWithPem(expectedPublicKeyPem, payload, response.Signature))
                {
                    rejectReason = "Ed25519 서명 검증 실패";
                    return false;
                }
            }
            // 3. 레거시 HMAC-SHA256 호환 검증: DISCOVERY_SECRET이 명시적으로 설정된 경우에만 허용
            else if (hasLegacySecret &&
                     (string.Equals(alg, "hmac-sha256", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(alg)))
            {
                if (string.IsNullOrWhiteSpace(response.Signature))
                {
                    rejectReason = "HMAC-SHA256 서명 누락";
                    return false;
                }

                byte[] keyBytes = Encoding.UTF8.GetBytes(expectedDiscoverySecret!);
                byte[] payloadBytes = Encoding.UTF8.GetBytes(payload);
                string expectedSig = Convert.ToHexString(HMACSHA256.HashData(keyBytes, payloadBytes)).ToLowerInvariant();

                if (!TotpService.FixedTimeEquals(response.Signature, expectedSig))
                {
                    rejectReason = "HMAC-SHA256 서명 불일치";
                    return false;
                }
            }
            else
            {
                // 미서명 응답 또는 알 수 없는 signature_alg 거부
                rejectReason = string.IsNullOrEmpty(alg)
                    ? "서명 알고리즘(signature_alg) 누락 (미서명 응답 거부)"
                    : $"지원하지 않거나 허용되지 않은 서명 알고리즘: {alg}";
                return false;
            }

            if (requireTrustedServer && !string.IsNullOrWhiteSpace(expectedServerId))
            {
                if (!string.Equals(response.ServerId, expectedServerId, StringComparison.Ordinal))
                {
                    rejectReason = $"server_id 불일치 (기대: {expectedServerId}, 수신: {response.ServerId})";
                    return false;
                }
            }

            return true;
        }

        private static DiscoveryResult? BuildFallbackResult(string? cachedUrl)
        {
            if (IsValidHttpUrl(cachedUrl))
            {
                string trimmed = cachedUrl!.Trim().TrimEnd('/');
                SimpleLogger.Log($"[Discovery] 캐싱된 서버 주소 폴백 사용: {trimmed}");
                return new DiscoveryResult
                {
                    Url = trimmed,
                    Verified = false
                };
            }

            return null;
        }

        public static bool IsValidHttpUrl(string? url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            return Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri? uri) &&
                   (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
        }

        private static string? ResolveDiscoveredUrl(UdpDiscoveryResponse response, IPAddress remoteAddress)
        {
            IPAddress remoteIp = remoteAddress.IsIPv4MappedToIPv6 ? remoteAddress.MapToIPv4() : remoteAddress;
            string remoteIpString = remoteIp.ToString();
            int fallbackPort = response.Port > 0 && response.Port <= 65535 ? response.Port : 3000;

            if (!string.IsNullOrWhiteSpace(response.BaseUrl))
            {
                string trimmedBaseUrl = response.BaseUrl.Trim().TrimEnd('/');
                if (Uri.TryCreate(trimmedBaseUrl, UriKind.Absolute, out Uri? baseUri) &&
                    (baseUri.Scheme == Uri.UriSchemeHttp || baseUri.Scheme == Uri.UriSchemeHttps))
                {
                    if (ShouldReplaceHostWithRemoteIp(baseUri.Host, remoteIp))
                    {
                        var builder = new UriBuilder(baseUri)
                        {
                            Host = remoteIpString
                        };
                        return builder.Uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
                    }

                    return trimmedBaseUrl;
                }

                // http/https 외 스킴이 명시된 경우 거부
                return null;
            }

            string targetHost = string.IsNullOrWhiteSpace(response.Host) || ShouldReplaceHostWithRemoteIp(response.Host.Trim(), remoteIp)
                ? remoteIpString
                : response.Host.Trim();

            string candidate = $"http://{targetHost}:{fallbackPort}";
            return IsValidHttpUrl(candidate) ? candidate : null;
        }

        private static bool ShouldReplaceHostWithRemoteIp(string host, IPAddress remoteIp)
        {
            if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (!IPAddress.TryParse(host, out IPAddress? advertisedIp))
            {
                // 도메인 이름은 리버스 프록시 등 의도된 주소일 수 있으므로 유지
                return false;
            }

            if (advertisedIp.IsIPv4MappedToIPv6)
            {
                advertisedIp = advertisedIp.MapToIPv4();
            }

            if (advertisedIp.Equals(remoteIp))
            {
                return false;
            }

            if (IPAddress.IsLoopback(advertisedIp) || advertisedIp.Equals(IPAddress.Any) || advertisedIp.Equals(IPAddress.IPv6Any))
            {
                return true;
            }

            // Docker 기본 브리지 네트워크(172.16.0.0/12) 등 컨테이너 내부 IP가 광고되고
            // 실제 응답 발신지가 다른 경우(예: 192.168.1.2) 발신지 IP로 보정
            if (advertisedIp.AddressFamily == AddressFamily.InterNetwork)
            {
                byte[] bytes = advertisedIp.GetAddressBytes();
                bool isDockerBridgeRange = bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31;
                if (isDockerBridgeRange)
                {
                    return true;
                }
            }

            return false;
        }

        private static List<IPAddress> GetBroadcastAddresses()
        {
            var result = new List<IPAddress> { IPAddress.Broadcast };

            try
            {
                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up ||
                        nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    {
                        continue;
                    }

                    var ipProps = nic.GetIPProperties();
                    foreach (var unicast in ipProps.UnicastAddresses)
                    {
                        if (unicast.Address.AddressFamily != AddressFamily.InterNetwork || unicast.IPv4Mask == null)
                            continue;

                        byte[] ipBytes = unicast.Address.GetAddressBytes();
                        byte[] maskBytes = unicast.IPv4Mask.GetAddressBytes();
                        byte[] broadcastBytes = new byte[4];

                        for (int i = 0; i < 4; i++)
                        {
                            broadcastBytes[i] = (byte)(ipBytes[i] | (maskBytes[i] ^ 255));
                        }

                        var bcast = new IPAddress(broadcastBytes);
                        if (!result.Contains(bcast))
                        {
                            result.Add(bcast);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                SimpleLogger.Log($"[Discovery] 서브넷 브로드캐스트 주소 조회 실패: {ex.Message}");
            }

            return result;
        }
    }
}

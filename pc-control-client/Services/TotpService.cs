using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace pc_control_client.Services
{
    /// <summary>
    /// 외부 패키지 없이 순수 .NET HMAC-SHA1로 구현한 RFC 6238 TOTP (Google Authenticator 호환) 서비스.
    /// 서버 장애/오프라인 상태에서도 유지보수 종료 및 서버 주소 잠금 해제를 검증할 수 있습니다.
    /// </summary>
    public static class TotpService
    {
        private const int TimeStepSeconds = 30;
        private const int CodeDigits = 6;
        private const string Base32Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

        /// <summary>
        /// Google Authenticator 호환 Base32 비밀키(기본 20바이트 = 160비트)를 생성합니다.
        /// </summary>
        public static string GenerateSecretBase32(int byteLength = 20)
        {
            byte[] bytes = RandomNumberGenerator.GetBytes(byteLength);
            return Base32Encode(bytes);
        }

        /// <summary>
        /// 입력된 6자리 OTP 코드가 현재 시각 기준 허용 오차(기본 ±1 스텝 = ±30초) 내에 유효한지 검증합니다.
        /// </summary>
        public static bool VerifyCode(string? base32Secret, string? inputCode, int allowedDriftSteps = 1)
        {
            if (string.IsNullOrWhiteSpace(base32Secret) || string.IsNullOrWhiteSpace(inputCode))
            {
                return false;
            }

            string normalizedCode = inputCode.Trim().Replace(" ", "").Replace("-", "");
            if (normalizedCode.Length != CodeDigits)
            {
                return false;
            }

            byte[]? key = TryBase32Decode(base32Secret);
            if (key == null || key.Length == 0)
            {
                return false;
            }

            long currentStep = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / TimeStepSeconds;
            byte[] inputBytes = Encoding.ASCII.GetBytes(normalizedCode);
            bool matched = false;

            for (int drift = -allowedDriftSteps; drift <= allowedDriftSteps; drift++)
            {
                string expected = ComputeCodeForStep(key, currentStep + drift);
                byte[] expectedBytes = Encoding.ASCII.GetBytes(expected);
                if (CryptographicOperations.FixedTimeEquals(inputBytes, expectedBytes))
                {
                    matched = true;
                }
            }

            return matched;
        }

        /// <summary>
        /// 지정된 타임 스텝에 대한 6자리 TOTP 코드를 계산합니다.
        /// </summary>
        public static string ComputeCodeForStep(byte[] key, long timeStep)
        {
            byte[] counterBytes = BitConverter.GetBytes(timeStep);
            if (BitConverter.IsLittleEndian)
            {
                Array.Reverse(counterBytes);
            }

            using var hmac = new HMACSHA1(key);
            byte[] hash = hmac.ComputeHash(counterBytes);

            int offset = hash[^1] & 0x0F;
            int binaryCode =
                ((hash[offset] & 0x7F) << 24) |
                ((hash[offset + 1] & 0xFF) << 16) |
                ((hash[offset + 2] & 0xFF) << 8) |
                (hash[offset + 3] & 0xFF);

            int otp = binaryCode % 1_000_000;
            return otp.ToString("D6");
        }

        /// <summary>
        /// Google Authenticator 등록용 otpauth:// URI를 생성합니다.
        /// </summary>
        public static string BuildProvisioningUri(string base32Secret, string accountName, string issuer = "PCControlClient")
        {
            string encodedIssuer = Uri.EscapeDataString(issuer);
            string encodedAccount = Uri.EscapeDataString(accountName);
            string cleanSecret = base32Secret.Trim().Replace(" ", "").Replace("-", "").ToUpperInvariant();
            return $"otpauth://totp/{encodedIssuer}:{encodedAccount}?secret={cleanSecret}&issuer={encodedIssuer}&algorithm=SHA1&digits={CodeDigits}&period={TimeStepSeconds}";
        }

        /// <summary>
        /// UDP 탐색 응답 서명(HMAC-SHA256)을 계산합니다.
        /// payload 형식: nonce|serverId|host|port|baseUrl
        /// </summary>
        public static string ComputeDiscoverySignature(string sharedSecret, string nonce, string? serverId, string? host, int port, string? baseUrl)
        {
            string payload = $"{nonce}|{serverId ?? string.Empty}|{host ?? string.Empty}|{port}|{baseUrl ?? string.Empty}";
            byte[] keyBytes = Encoding.UTF8.GetBytes(sharedSecret);
            byte[] payloadBytes = Encoding.UTF8.GetBytes(payload);
            byte[] hash = HMACSHA256.HashData(keyBytes, payloadBytes);
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        /// <summary>
        /// 상수 시간 비교로 두 문자열의 일치 여부를 검증합니다.
        /// </summary>
        public static bool FixedTimeEquals(string? a, string? b)
        {
            if (a == null || b == null) return false;
            byte[] bytesA = Encoding.UTF8.GetBytes(a);
            byte[] bytesB = Encoding.UTF8.GetBytes(b);
            return CryptographicOperations.FixedTimeEquals(bytesA, bytesB);
        }

        public static string Base32Encode(byte[] data)
        {
            if (data.Length == 0) return string.Empty;

            var sb = new StringBuilder((data.Length * 8 + 4) / 5);
            int buffer = data[0];
            int next = 1;
            int bitsLeft = 8;

            while (bitsLeft > 0 || next < data.Length)
            {
                if (bitsLeft < 5)
                {
                    if (next < data.Length)
                    {
                        buffer <<= 8;
                        buffer |= data[next++] & 0xFF;
                        bitsLeft += 8;
                    }
                    else
                    {
                        int pad = 5 - bitsLeft;
                        buffer <<= pad;
                        bitsLeft += pad;
                    }
                }

                int index = 0x1F & (buffer >> (bitsLeft - 5));
                bitsLeft -= 5;
                sb.Append(Base32Alphabet[index]);
            }

            return sb.ToString();
        }

        public static byte[]? TryBase32Decode(string input)
        {
            string clean = input.Trim().Replace(" ", "").Replace("-", "").TrimEnd('=').ToUpperInvariant();
            if (clean.Length == 0) return null;

            var bytes = new List<byte>(clean.Length * 5 / 8);
            int buffer = 0;
            int bitsLeft = 0;

            foreach (char c in clean)
            {
                int val = Base32Alphabet.IndexOf(c);
                if (val < 0)
                {
                    return null;
                }

                buffer = (buffer << 5) | val;
                bitsLeft += 5;

                if (bitsLeft >= 8)
                {
                    bytes.Add((byte)((buffer >> (bitsLeft - 8)) & 0xFF));
                    bitsLeft -= 8;
                }
            }

            return bytes.ToArray();
        }
    }
}

using System;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace pc_control_client.Services
{
    /// <summary>
    /// 외부 NuGet 패키지 없이 순수 C#(.NET BigInteger + SHA-512)으로 구현한
    /// RFC 8032 Ed25519 공개키 서명 검증 및 Discovery 검증 유틸리티.
    /// </summary>
    public static class Ed25519Verifier
    {
        private const string PemHeader = "-----BEGIN PUBLIC KEY-----";
        private const string PemFooter = "-----END PUBLIC KEY-----";

        // RFC 8410 Ed25519 SubjectPublicKeyInfo DER 고정 프리픽스 (12바이트)
        // 30 2A 30 05 06 03 2B 65 70 03 21 00
        private static readonly byte[] Ed25519SpkiPrefix =
        {
            0x30, 0x2A, 0x30, 0x05, 0x06, 0x03, 0x2B, 0x65, 0x70, 0x03, 0x21, 0x00
        };

        private static readonly Regex NonceRegex = new(
            "^[A-Za-z0-9._-]{1,128}$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        // Curve25519 / Edwards25519 상수 (RFC 8032 Section 5.1)
        private static readonly BigInteger P = (BigInteger.One << 255) - 19;
        private static readonly BigInteger L = (BigInteger.One << 252) +
            BigInteger.Parse("27742317777372353535851937790883648493", CultureInfo.InvariantCulture);
        private static readonly BigInteger D = Mod(
            -121665 * ModInverse(121666, P),
            P);
        private static readonly BigInteger SqrtM1 = BigInteger.ModPow(2, (P - 1) / 4, P);
        private static readonly Point BasePoint = CreateBasePoint();

        private readonly struct Point
        {
            public readonly BigInteger X;
            public readonly BigInteger Y;
            public readonly BigInteger Z;
            public readonly BigInteger T;

            public Point(BigInteger x, BigInteger y, BigInteger z, BigInteger t)
            {
                X = x;
                Y = y;
                Z = z;
                T = t;
            }

            public static readonly Point Identity = new(BigInteger.Zero, BigInteger.One, BigInteger.One, BigInteger.Zero);
        }

        private static Point CreateBasePoint()
        {
            BigInteger by = Mod(4 * ModInverse(5, P), P);
            BigInteger bx = RecoverX(by, 0)
                ?? throw new InvalidOperationException("Failed to initialize Ed25519 base point.");
            return new Point(bx, by, BigInteger.One, Mod(bx * by, P));
        }

        /// <summary>
        /// 탐색 요청 nonce가 규격(^[A-Za-z0-9._-]+$, 길이 1~128)에 맞는지 검증합니다.
        /// </summary>
        public static bool IsValidNonce(string? nonce)
        {
            return !string.IsNullOrEmpty(nonce) && NonceRegex.IsMatch(nonce);
        }

        /// <summary>
        /// 안전한 탐색 요청 nonce(32자 소문자 hex)를 생성합니다.
        /// </summary>
        public static string GenerateNonce()
        {
            return Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        }

        /// <summary>
        /// 포트 문자열을 서명 원문 규칙(정수로 자른 문자열, null/빈 값/비숫자면 '')에 맞게 정규화합니다.
        /// </summary>
        public static string NormalizePortString(string? rawPort)
        {
            if (string.IsNullOrWhiteSpace(rawPort))
            {
                return string.Empty;
            }

            string trimmed = rawPort.Trim();
            if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out long intPort))
            {
                return intPort.ToString(CultureInfo.InvariantCulture);
            }

            if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out double floatPort) &&
                !double.IsNaN(floatPort) && !double.IsInfinity(floatPort))
            {
                long truncated = (long)Math.Truncate(floatPort);
                return truncated.ToString(CultureInfo.InvariantCulture);
            }

            return string.Empty;
        }

        /// <summary>
        /// UDP Discovery 서명 대상 원문(UTF-8 문자열)을 생성합니다.
        /// [nonce ?? '', server_id ?? '', host ?? '', portStr, base_url ?? ''].join('|')
        /// </summary>
        public static string BuildDiscoverySignaturePayload(
            string? nonce,
            string? serverId,
            string? host,
            string? rawPort,
            string? baseUrl)
        {
            string portStr = NormalizePortString(rawPort);
            return string.Join('|',
                nonce ?? string.Empty,
                serverId ?? string.Empty,
                host ?? string.Empty,
                portStr,
                baseUrl ?? string.Empty);
        }

        /// <summary>
        /// 공개키 PEM(trim() 후 SHA-256 hex 소문자 앞 16자) fingerprint를 계산합니다.
        /// </summary>
        public static string ComputePublicKeyFingerprint(string publicKeyPem)
        {
            string trimmed = publicKeyPem.Trim();
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(trimmed));
            return Convert.ToHexString(hash).ToLowerInvariant().Substring(0, 16);
        }

        /// <summary>
        /// SPKI PEM 문자열에서 Ed25519 원시 공개키(32바이트)를 추출합니다.
        /// </summary>
        public static bool TryParseSpkiPublicKeyPem(string? pem, out byte[] publicKey32)
        {
            publicKey32 = Array.Empty<byte>();
            if (string.IsNullOrWhiteSpace(pem))
            {
                return false;
            }

            string normalized = pem.Trim();
            int headerIndex = normalized.IndexOf(PemHeader, StringComparison.Ordinal);
            int footerIndex = normalized.IndexOf(PemFooter, StringComparison.Ordinal);
            if (headerIndex < 0 || footerIndex <= headerIndex)
            {
                return false;
            }

            int start = headerIndex + PemHeader.Length;
            string base64Body = normalized.Substring(start, footerIndex - start)
                .Replace("\r", string.Empty)
                .Replace("\n", string.Empty)
                .Replace(" ", string.Empty)
                .Replace("\t", string.Empty);

            byte[] der;
            try
            {
                der = Convert.FromBase64String(base64Body);
            }
            catch (FormatException)
            {
                return false;
            }

            if (der.Length != Ed25519SpkiPrefix.Length + 32)
            {
                return false;
            }

            for (int i = 0; i < Ed25519SpkiPrefix.Length; i++)
            {
                if (der[i] != Ed25519SpkiPrefix[i])
                {
                    return false;
                }
            }

            publicKey32 = new byte[32];
            Buffer.BlockCopy(der, Ed25519SpkiPrefix.Length, publicKey32, 0, 32);
            return true;
        }

        /// <summary>
        /// SPKI PEM 공개키와 Base64 인코딩된 Ed25519 서명으로 메시지를 검증합니다.
        /// </summary>
        public static bool VerifyWithPem(string? publicKeyPem, string? message, string? signatureBase64)
        {
            if (message == null || string.IsNullOrWhiteSpace(signatureBase64))
            {
                return false;
            }

            if (!TryParseSpkiPublicKeyPem(publicKeyPem, out byte[] publicKey))
            {
                return false;
            }

            byte[] signature;
            try
            {
                signature = Convert.FromBase64String(signatureBase64.Trim());
            }
            catch (FormatException)
            {
                return false;
            }

            return VerifyRaw(publicKey, Encoding.UTF8.GetBytes(message), signature);
        }

        /// <summary>
        /// RFC 8032 Section 5.1.7 Ed25519 서명 검증.
        /// </summary>
        public static bool VerifyRaw(byte[] publicKey32, byte[] message, byte[] signature64)
        {
            if (publicKey32 == null || publicKey32.Length != 32 ||
                message == null ||
                signature64 == null || signature64.Length != 64)
            {
                return false;
            }

            // S >= L 인 비정규 서명 거부
            byte[] sBytes = new byte[32];
            Buffer.BlockCopy(signature64, 32, sBytes, 0, 32);
            BigInteger s = new BigInteger(sBytes, isUnsigned: true, isBigEndian: false);
            if (s >= L)
            {
                return false;
            }

            byte[] rBytes = new byte[32];
            Buffer.BlockCopy(signature64, 0, rBytes, 0, 32);

            if (!TryDecodePoint(publicKey32, out Point pointA))
            {
                return false;
            }

            if (!TryDecodePoint(rBytes, out Point pointR))
            {
                return false;
            }

            // h = SHA-512(R || A || M) mod L
            byte[] digestInput = new byte[64 + message.Length];
            Buffer.BlockCopy(rBytes, 0, digestInput, 0, 32);
            Buffer.BlockCopy(publicKey32, 0, digestInput, 32, 32);
            Buffer.BlockCopy(message, 0, digestInput, 64, message.Length);

            byte[] hDigest = SHA512.HashData(digestInput);
            BigInteger h = Mod(new BigInteger(hDigest, isUnsigned: true, isBigEndian: false), L);

            // [S]B == R + [h]A
            Point left = ScalarMultiply(BasePoint, s);
            Point right = PointAdd(pointR, ScalarMultiply(pointA, h));

            return PointsEqual(left, right);
        }

        private static bool TryDecodePoint(byte[] encoded, out Point point)
        {
            point = Point.Identity;
            if (encoded.Length != 32)
            {
                return false;
            }

            byte[] yBytes = (byte[])encoded.Clone();
            int xSign = (yBytes[31] >> 7) & 1;
            yBytes[31] &= 0x7F;

            BigInteger y = new BigInteger(yBytes, isUnsigned: true, isBigEndian: false);
            if (y >= P)
            {
                return false;
            }

            BigInteger? x = RecoverX(y, xSign);
            if (!x.HasValue)
            {
                return false;
            }

            point = new Point(x.Value, y, BigInteger.One, Mod(x.Value * y, P));
            return true;
        }

        private static BigInteger? RecoverX(BigInteger y, int sign)
        {
            if (y >= P)
            {
                return null;
            }

            BigInteger y2 = Mod(y * y, P);
            BigInteger numerator = Mod(y2 - 1, P);
            BigInteger denominator = Mod(D * y2 + 1, P);
            if (denominator.IsZero)
            {
                return null;
            }

            BigInteger x2 = Mod(numerator * ModInverse(denominator, P), P);
            if (x2.IsZero)
            {
                return sign == 1 ? null : BigInteger.Zero;
            }

            BigInteger x = BigInteger.ModPow(x2, (P + 3) / 8, P);
            BigInteger diff = Mod(x * x - x2, P);
            if (!diff.IsZero)
            {
                x = Mod(x * SqrtM1, P);
            }

            if (!Mod(x * x - x2, P).IsZero)
            {
                return null;
            }

            if ((int)(x & 1) != sign)
            {
                x = P - x;
            }

            return x;
        }

        private static Point PointAdd(Point p1, Point p2)
        {
            // Extended twisted Edwards coordinates addition (RFC 8032 Section 5.1.4)
            BigInteger a = Mod(Mod(p1.Y - p1.X, P) * Mod(p2.Y - p2.X, P), P);
            BigInteger b = Mod(Mod(p1.Y + p1.X, P) * Mod(p2.Y + p2.X, P), P);
            BigInteger c = Mod(p1.T * 2 * D * p2.T, P);
            BigInteger d = Mod(p1.Z * 2 * p2.Z, P);
            BigInteger e = Mod(b - a, P);
            BigInteger f = Mod(d - c, P);
            BigInteger g = Mod(d + c, P);
            BigInteger h = Mod(b + a, P);

            return new Point(
                Mod(e * f, P),
                Mod(g * h, P),
                Mod(f * g, P),
                Mod(e * h, P));
        }

        private static Point ScalarMultiply(Point p, BigInteger scalar)
        {
            Point result = Point.Identity;
            Point current = p;
            BigInteger k = scalar;

            while (k > 0)
            {
                if (!k.IsEven)
                {
                    result = PointAdd(result, current);
                }

                current = PointAdd(current, current);
                k >>= 1;
            }

            return result;
        }

        private static bool PointsEqual(Point p1, Point p2)
        {
            BigInteger x1z2 = Mod(p1.X * p2.Z, P);
            BigInteger x2z1 = Mod(p2.X * p1.Z, P);
            BigInteger y1z2 = Mod(p1.Y * p2.Z, P);
            BigInteger y2z1 = Mod(p2.Y * p1.Z, P);
            return x1z2 == x2z1 && y1z2 == y2z1;
        }

        private static BigInteger Mod(BigInteger value, BigInteger modulus)
        {
            BigInteger r = value % modulus;
            return r < 0 ? r + modulus : r;
        }

        private static BigInteger ModInverse(BigInteger value, BigInteger modulus)
        {
            return BigInteger.ModPow(Mod(value, modulus), modulus - 2, modulus);
        }
    }
}

using System.Security.Cryptography;
using System.Text;

namespace Voyager.Shared.Crypto;

/// <summary>
/// Standard RFC 6238 TOTP (HMAC-SHA1, 6-digit, 30-second window) helper for MFA.
/// </summary>
public static class TotpHelper
{
    private const string Base32Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    public static string GenerateSecretBase32(int byteLength = 20)
    {
        var bytes = RandomNumberGenerator.GetBytes(byteLength);
        return ToBase32(bytes);
    }

    public static string BuildOtpAuthUri(string issuer, string accountEmail, string secretBase32)
    {
        var encodedIssuer = Uri.EscapeDataString(issuer);
        var encodedAccount = Uri.EscapeDataString(accountEmail);
        return $"otpauth://totp/{encodedIssuer}:{encodedAccount}?secret={secretBase32}&issuer={encodedIssuer}&digits=6&period=30";
    }

    public static string ComputeCode(string secretBase32, DateTimeOffset? utcNow = null)
    {
        var timeStep = (utcNow ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds() / 30;
        return ComputeCodeForStep(FromBase32(secretBase32), timeStep);
    }

    public static bool VerifyCode(string secretBase32, string? code, int allowedStepDrift = 1, DateTimeOffset? utcNow = null)
    {
        if (string.IsNullOrWhiteSpace(code)) return false;
        var clean = code.Trim().Replace(" ", "");
        if (clean.Length != 6 || !clean.All(char.IsDigit)) return false;

        var key = FromBase32(secretBase32);
        var currentStep = (utcNow ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds() / 30;

        for (long offset = -allowedStepDrift; offset <= allowedStepDrift; offset++)
        {
            var candidate = ComputeCodeForStep(key, currentStep + offset);
            if (CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(candidate),
                Encoding.ASCII.GetBytes(clean)))
            {
                return true;
            }
        }

        return false;
    }

    private static string ComputeCodeForStep(byte[] key, long step)
    {
        Span<byte> counter = stackalloc byte[8];
        for (int i = 7; i >= 0; i--)
        {
            counter[i] = (byte)(step & 0xff);
            step >>= 8;
        }

        using var hmac = new HMACSHA1(key);
        var hash = hmac.ComputeHash(counter.ToArray());
        int offset = hash[^1] & 0x0f;
        int binary = ((hash[offset] & 0x7f) << 24)
                   | ((hash[offset + 1] & 0xff) << 16)
                   | ((hash[offset + 2] & 0xff) << 8)
                   | (hash[offset + 3] & 0xff);

        int otp = binary % 1_000_000;
        return otp.ToString("D6");
    }

    private static string ToBase32(byte[] data)
    {
        var result = new StringBuilder((data.Length * 8 + 4) / 5);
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
                    buffer |= data[next++] & 0xff;
                    bitsLeft += 8;
                }
                else
                {
                    int pad = 5 - bitsLeft;
                    buffer <<= pad;
                    bitsLeft += pad;
                }
            }

            int index = 0x1f & (buffer >> (bitsLeft - 5));
            bitsLeft -= 5;
            result.Append(Base32Alphabet[index]);
        }

        return result.ToString();
    }

    private static byte[] FromBase32(string base32)
    {
        var clean = base32.Trim().TrimEnd('=').ToUpperInvariant();
        var output = new List<byte>(clean.Length * 5 / 8);
        int buffer = 0;
        int bitsLeft = 0;

        foreach (char c in clean)
        {
            int val = Base32Alphabet.IndexOf(c);
            if (val < 0) throw new FormatException("Invalid Base32 character.");
            buffer <<= 5;
            buffer |= val & 0x1f;
            bitsLeft += 5;

            if (bitsLeft >= 8)
            {
                output.Add((byte)((buffer >> (bitsLeft - 8)) & 0xff));
                bitsLeft -= 8;
            }
        }

        return output.ToArray();
    }
}

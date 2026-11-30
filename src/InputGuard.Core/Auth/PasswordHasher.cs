using System.Security.Cryptography;

namespace InputGuard.Core.Auth;

public enum AppCredentialKind
{
    Pin4Digits = 0,
    Pin6Digits = 1,
    AlphanumericSymbols = 2
}

public sealed record PasswordHashRecord(
    string Algorithm,
    int Iterations,
    string SaltBase64,
    string HashBase64)
{
    public bool IsStructurallyValid()
    {
        if (!string.Equals(Algorithm, PasswordHasher.AlgorithmName, StringComparison.Ordinal))
        {
            return false;
        }

        if (Iterations < PasswordHasher.MinIterations || Iterations > PasswordHasher.MaxIterations)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(SaltBase64) || string.IsNullOrWhiteSpace(HashBase64))
        {
            return false;
        }

        try
        {
            byte[] salt = Convert.FromBase64String(SaltBase64);
            byte[] hash = Convert.FromBase64String(HashBase64);
            return salt.Length == PasswordHasher.SaltByteLength && hash.Length == PasswordHasher.HashByteLength;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}

public static class PasswordHasher
{
    public const string AlgorithmName = "PBKDF2-SHA256";
    public const int DefaultIterations = 210_000;
    public const int MinIterations = 100_000;
    public const int MaxIterations = 1_000_000;
    public const int SaltByteLength = 16;
    public const int HashByteLength = 32;
    public const int MinPasswordLength = 4;
    public const int MaxPasswordLength = 256;

    public static (bool IsValid, string? ErrorMessage) ValidateNewPassword(
        string? password,
        AppCredentialKind kind = AppCredentialKind.AlphanumericSymbols)
    {
        if (string.IsNullOrWhiteSpace(password))
        {
            return (false, "Mã PIN / mật khẩu không được để trống hoặc chỉ chứa khoảng trắng.");
        }

        switch (kind)
        {
            case AppCredentialKind.Pin4Digits:
                if (password.Length != 4 || !IsAsciiDigitsOnly(password))
                {
                    return (false, "Mã PIN 4 số bắt buộc gồm đúng 4 chữ số (0–9).");
                }
                return (true, null);

            case AppCredentialKind.Pin6Digits:
                if (password.Length != 6 || !IsAsciiDigitsOnly(password))
                {
                    return (false, "Mã PIN 6 số bắt buộc gồm đúng 6 chữ số (0–9).");
                }
                return (true, null);

            case AppCredentialKind.AlphanumericSymbols:
            default:
                if (password.Length < MinPasswordLength)
                {
                    return (false, $"Mã PIN / mật khẩu phải có ít nhất {MinPasswordLength} ký tự.");
                }

                if (password.Length > MaxPasswordLength)
                {
                    return (false, $"Mã PIN / mật khẩu không vượt quá {MaxPasswordLength} ký tự.");
                }

                bool hasLetter = false;
                bool hasDigit = false;
                bool hasSymbol = false;

                foreach (char ch in password)
                {
                    if (char.IsLetter(ch)) hasLetter = true;
                    else if (char.IsDigit(ch)) hasDigit = true;
                    else if (!char.IsControl(ch)) hasSymbol = true;
                }

                int classes = (hasLetter ? 1 : 0) + (hasDigit ? 1 : 0) + (hasSymbol ? 1 : 0);
                if (classes < 2 && IsAsciiDigitsOnly(password))
                {
                    return (false, "Chế độ PIN kết hợp (kiểu Windows Hello) cần kết hợp chữ cái với số hoặc ký tự đặc biệt (nếu chỉ dùng số, hãy chọn chế độ PIN 4 số hoặc 6 số).");
                }

                return (true, null);
        }
    }

    public static PasswordHashRecord HashPassword(
        string password,
        AppCredentialKind kind = AppCredentialKind.AlphanumericSymbols)
    {
        var (isValid, error) = ValidateNewPassword(password, kind);
        if (!isValid)
        {
            throw new ArgumentException(error, nameof(password));
        }

        byte[] salt = RandomNumberGenerator.GetBytes(SaltByteLength);
        byte[] hash = Rfc2898DeriveBytes.Pbkdf2(
            password,
            salt,
            DefaultIterations,
            HashAlgorithmName.SHA256,
            HashByteLength);

        return new PasswordHashRecord(
            AlgorithmName,
            DefaultIterations,
            Convert.ToBase64String(salt),
            Convert.ToBase64String(hash));
    }

    public static bool VerifyPassword(string? candidatePassword, PasswordHashRecord? record)
    {
        if (string.IsNullOrEmpty(candidatePassword) || candidatePassword.Length > MaxPasswordLength)
        {
            return false;
        }

        if (record is null || !record.IsStructurallyValid())
        {
            return false;
        }

        byte[] salt;
        byte[] expectedHash;
        try
        {
            salt = Convert.FromBase64String(record.SaltBase64);
            expectedHash = Convert.FromBase64String(record.HashBase64);
        }
        catch (FormatException)
        {
            return false;
        }

        byte[] actualHash = Rfc2898DeriveBytes.Pbkdf2(
            candidatePassword,
            salt,
            record.Iterations,
            HashAlgorithmName.SHA256,
            expectedHash.Length);

        try
        {
            return CryptographicOperations.FixedTimeEquals(actualHash, expectedHash);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(actualHash);
        }
    }

    public static bool IsAsciiDigitsOnly(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        foreach (char c in value)
        {
            if (c is < '0' or > '9')
            {
                return false;
            }
        }

        return true;
    }
}

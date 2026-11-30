using InputGuard.Core.Auth;

namespace InputGuard.Tests;

public sealed class PasswordHasherTests
{
    [Fact]
    public void HashAndVerify_ValidPassword_SucceedsAndUsesUniqueSalts()
    {
        var first = PasswordHasher.HashPassword("MySecret#2026");
        var second = PasswordHasher.HashPassword("MySecret#2026");

        Assert.NotEqual(first.SaltBase64, second.SaltBase64);
        Assert.NotEqual(first.HashBase64, second.HashBase64);
        Assert.True(PasswordHasher.VerifyPassword("MySecret#2026", first));
        Assert.True(PasswordHasher.VerifyPassword("MySecret#2026", second));
        Assert.False(PasswordHasher.VerifyPassword("mysecret#2026", first));
        Assert.False(PasswordHasher.VerifyPassword("WrongPass", first));
    }

    [Fact]
    public void ValidatePin4AndPin6AndComplexFormats_EnforcesExactWindowsHelloStyleRules()
    {
        // PIN 4 digits
        Assert.True(PasswordHasher.ValidateNewPassword("2468", AppCredentialKind.Pin4Digits).IsValid);
        Assert.False(PasswordHasher.ValidateNewPassword("246", AppCredentialKind.Pin4Digits).IsValid);
        Assert.False(PasswordHasher.ValidateNewPassword("24680", AppCredentialKind.Pin4Digits).IsValid);
        Assert.False(PasswordHasher.ValidateNewPassword("24a8", AppCredentialKind.Pin4Digits).IsValid);

        // PIN 6 digits
        Assert.True(PasswordHasher.ValidateNewPassword("135790", AppCredentialKind.Pin6Digits).IsValid);
        Assert.False(PasswordHasher.ValidateNewPassword("1234", AppCredentialKind.Pin6Digits).IsValid);
        Assert.False(PasswordHasher.ValidateNewPassword("1234567", AppCredentialKind.Pin6Digits).IsValid);
        Assert.False(PasswordHasher.ValidateNewPassword("12345#", AppCredentialKind.Pin6Digits).IsValid);

        // Complex PIN (letters + digits / symbols like Windows Hello)
        Assert.True(PasswordHasher.ValidateNewPassword("Win#2026", AppCredentialKind.AlphanumericSymbols).IsValid);
        Assert.True(PasswordHasher.ValidateNewPassword("Abc9", AppCredentialKind.AlphanumericSymbols).IsValid);
        Assert.False(PasswordHasher.ValidateNewPassword("1234", AppCredentialKind.AlphanumericSymbols).IsValid);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("123")]
    public void ValidateNewPassword_InvalidInputs_ReturnsFalse(string? invalidPassword)
    {
        var (valid, error) = PasswordHasher.ValidateNewPassword(invalidPassword);
        Assert.False(valid);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void ValidateNewPassword_ExceedsMaxLength_ReturnsFalse()
    {
        string huge = new('a', PasswordHasher.MaxPasswordLength + 1);
        var (valid, _) = PasswordHasher.ValidateNewPassword(huge);
        Assert.False(valid);
    }

    [Fact]
    public void VerifyPassword_RejectsUntrustedOrTamperedHashRecords()
    {
        var validRecord = PasswordHasher.HashPassword("123456", AppCredentialKind.Pin6Digits);

        var excessiveIterations = validRecord with { Iterations = 2_000_000_000 };
        var weakIterations = validRecord with { Iterations = 10 };
        var wrongAlgorithm = validRecord with { Algorithm = "MD5" };
        var badBase64 = validRecord with { HashBase64 = "%%%not_base64%%%" };

        Assert.False(PasswordHasher.VerifyPassword("123456", excessiveIterations));
        Assert.False(PasswordHasher.VerifyPassword("123456", weakIterations));
        Assert.False(PasswordHasher.VerifyPassword("123456", wrongAlgorithm));
        Assert.False(PasswordHasher.VerifyPassword("123456", badBase64));
        Assert.False(PasswordHasher.VerifyPassword(null, validRecord));
        Assert.False(PasswordHasher.VerifyPassword("", validRecord));
    }
}

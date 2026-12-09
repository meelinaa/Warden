using Warden.Application.Security;

namespace Warden.Tests.Application.Security;

public class PasswordHashTests
{
    /// <summary>
    /// Fewer iterations than in production, so the tests are faster. It is still a valid hash.
    /// </summary>
    private static readonly string Hash = PasswordHash.Create("correct horse battery", PasswordHash.MinIterations);

    // [R]IGHT: Only the right password belongs to the hash
    [Fact]
    public void Verify_AcceptsOnlyTheRightPassword()
    {
        // Act & Assert
        Assert.True(PasswordHash.Verify("correct horse battery", Hash));
        Assert.False(PasswordHash.Verify("correct horse batterY", Hash));
        Assert.False(PasswordHash.Verify("", Hash));
    }

    // [R]IGHT: The hash has a random salt, so the same password never has the same hash
    [Fact]
    public void Create_UsesNewSaltEveryTime()
    {
        // Act
        var other = PasswordHash.Create("correct horse battery", PasswordHash.MinIterations);

        // Assert
        Assert.NotEqual(Hash, other);
        Assert.True(PasswordHash.Verify("correct horse battery", other));
    }

    // [R]IGHT: The format names the algorithm and the iterations, so they can be changed later
    [Fact]
    public void Create_UsesRecommendedIterations()
    {
        // Act
        var parts = PasswordHash.Create("correct horse battery").Split('$');

        // Assert
        Assert.Equal(["pbkdf2-sha256", "600000"], parts[..2]);
        Assert.Equal((24, 44), (parts[2].Length, parts[3].Length)); // 16 and 32 bytes in Base64
    }

    // [E]RROR: A hash in the wrong format, or one that would be too easy to crack, is not accepted
    [Theory]
    [InlineData("")]
    [InlineData("correct horse battery")]
    [InlineData("pbkdf2-sha1$600000$AAAAAAAAAAAAAAAAAAAAAA==$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    [InlineData("pbkdf2-sha256$99999$AAAAAAAAAAAAAAAAAAAAAA==$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    [InlineData("pbkdf2-sha256$-600000$AAAAAAAAAAAAAAAAAAAAAA==$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    [InlineData("pbkdf2-sha256$600000$AAAAAAAAAAAAAAAAAAAA$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    [InlineData("pbkdf2-sha256$600000$AAAAAAAAAAAAAAAAAAAAAA==$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("pbkdf2-sha256$600000$no base64!$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    [InlineData("pbkdf2-sha256$600000$AAAAAAAAAAAAAAAAAAAAAA==$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=$extra")]
    public void IsValid_RejectsWrongFormat(string hash)
    {
        // Act & Assert
        Assert.False(PasswordHash.IsValid(hash));
        Assert.False(PasswordHash.Verify("correct horse battery", hash));
    }

    // [C]ROSS-CHECK: The examples above only fail because of the change that each of them contains
    [Fact]
    public void IsValid_AcceptsCreatedHash()
    {
        // Act & Assert
        Assert.True(PasswordHash.IsValid(Hash));
        Assert.True(PasswordHash.IsValid("pbkdf2-sha256$600000$AAAAAAAAAAAAAAAAAAAAAA==$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA="));
    }
}

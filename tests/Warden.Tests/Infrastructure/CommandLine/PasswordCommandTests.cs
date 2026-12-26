using Warden.Application.Security;
using Warden.Infrastructure.CommandLine;

namespace Warden.Tests.Infrastructure.CommandLine;

public class PasswordCommandTests
{
    private readonly StringWriter _output = new();
    private readonly StringWriter _error = new();
    private readonly List<string> _prompts = [];

    private int Run(bool confirm, params string?[] input)
    {
        var answers = new Queue<string?>(input);
        return PasswordCommand.Run(prompt =>
        {
            _prompts.Add(prompt);
            return answers.Dequeue();
        }, confirm, _output, _error);
    }

    // [R]IGHT: The output only contains the hash, so a script can use it
    [Fact]
    public void Run_WritesHashOfPassword()
    {
        // Act
        var exitCode = Run(confirm: true, "correct horse battery", "correct horse battery");

        // Assert
        Assert.Equal(0, exitCode);
        Assert.True(PasswordHash.Verify("correct horse battery", _output.ToString().Trim()));
        Assert.Equal(["Password: ", "Repeat the password: "], _prompts);
        Assert.Equal("", _error.ToString());
    }

    // [R]IGHT: A password from another program is not repeated
    [Fact]
    public void Run_ReadsPasswordOnce_WithoutConfirmation()
    {
        // Act
        var exitCode = Run(confirm: false, "correct horse battery");

        // Assert
        Assert.Equal(0, exitCode);
        Assert.Single(_prompts);
    }

    // [B]OUNDARY: A short password could be guessed
    [Theory]
    [InlineData("12345678901", 1)]
    [InlineData("123456789012", 0)]
    [InlineData(null, 1)]
    public void Run_NeedsAtLeastTwelveCharacters(string? password, int expectedExitCode)
    {
        // Act
        var exitCode = Run(confirm: false, password);

        // Assert
        Assert.Equal(expectedExitCode, exitCode);
        Assert.Equal(expectedExitCode == 1 ? "The password needs at least 12 characters." : "", _error.ToString().Trim());
    }

    // [E]RROR: Nobody can see the password, so a typing mistake must not end up in the hash
    [Fact]
    public void Run_Fails_WhenRepeatedPasswordIsDifferent()
    {
        // Act
        var exitCode = Run(confirm: true, "correct horse battery", "correct horse batteyr");

        // Assert
        Assert.Equal(1, exitCode);
        Assert.Equal("The passwords are different.", _error.ToString().Trim());
        Assert.Equal("", _output.ToString());
    }
}

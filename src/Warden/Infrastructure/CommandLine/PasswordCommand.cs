using System.Text;
using Warden.Application.Security;

namespace Warden.Infrastructure.CommandLine;

/// <summary>
/// <c>Warden.exe hash-password</c> reads a password and writes its hash for the setting Dashboard:PasswordHash.
/// Only the hash is written to the output, so a script can use it. The password itself is never shown.
/// </summary>
public static class PasswordCommand
{
    public const string Name = "hash-password";

    /// <summary>
    /// A password that people have to choose themselves should be long rather than complicated.
    /// </summary>
    internal const int MinLength = 12;

    /// <summary>
    /// Runs the command in the console. If the password comes from another program, it is not repeated.
    /// </summary>
    /// <returns>The exit code: 0 if the hash has been written.</returns>
    public static int RunInConsole() => Run(ReadFromConsole, confirm: !Console.IsInputRedirected, Console.Out, Console.Error);

    /// <param name="readPassword">Shows the prompt and reads a password.</param>
    /// <param name="confirm">True if the password has to be entered twice, because nobody can see it.</param>
    internal static int Run(Func<string, string?> readPassword, bool confirm, TextWriter output, TextWriter error)
    {
        string password = readPassword("Password: ") ?? "";
        if (password.Length < MinLength)
        {
            error.WriteLine($"The password needs at least {MinLength} characters.");
            return 1;
        }

        if (confirm && readPassword("Repeat the password: ") != password)
        {
            error.WriteLine("The passwords are different.");
            return 1;
        }

        output.WriteLine(PasswordHash.Create(password));
        return 0;
    }

    /// <summary>
    /// Reads a password without showing it. The prompt is written to the error output, so the output only contains the hash.
    /// </summary>
    private static string? ReadFromConsole(string prompt)
    {
        // The script sends the password as UTF-8. The code page of the console would change characters like € or ä.
        if (Console.IsInputRedirected)
        {
            using StreamReader reader = new(Console.OpenStandardInput(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return reader.ReadLine();
        }

        Console.Error.Write(prompt);
        StringBuilder password = new();
        while (Console.ReadKey(intercept: true) is { Key: not ConsoleKey.Enter } key)
        {
            if (key.Key == ConsoleKey.Backspace)
                password.Length = Math.Max(0, password.Length - 1);
            else if (!char.IsControl(key.KeyChar))
                password.Append(key.KeyChar);
        }

        Console.Error.WriteLine();
        return password.ToString();
    }
}

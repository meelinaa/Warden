using System.Diagnostics;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace Warden.ArchitectureTests;

/// <summary>
/// Checks that Warden never uses the real clock directly, but only its TimeProvider. Tests can replace it, so they do not have to wait.
/// </summary>
public class ClockTests
{
    private static readonly Type[] TypesWithRealClock = [typeof(Stopwatch), typeof(Timer), typeof(System.Timers.Timer)];

    private static readonly string[] MethodsWithRealClock =
    [
        "DateTime.get_Now", "DateTime.get_UtcNow", "DateTime.get_Today", "DateTimeOffset.get_Now", "DateTimeOffset.get_UtcNow",
        "Environment.get_TickCount", "Environment.get_TickCount64", "Thread.Sleep", "CancellationTokenSource.CancelAfter", "HttpClient.set_Timeout"
    ];

    // [R]IGHT: All times come from the TimeProvider
    [Fact]
    public void Warden_NeverUsesTheRealClock()
    {
        // Act
        var violations = GetUsedMethods().Where(method => UsesRealClock(method) || IgnoresOverloadWithTimeProvider(method)).Select(Describe);

        // Assert
        Assert.Equal("", string.Join(Environment.NewLine, violations));
    }

    // [C]ROSS-CHECK: Without any methods, the test above would always be green
    [Fact]
    public void GetUsedMethods_FindsMethodsInAsyncCode()
    {
        // Act
        var methods = GetUsedMethods().Select(Describe).ToList();

        // Assert
        Assert.Contains("Task.Delay(TimeSpan, TimeProvider, CancellationToken)", methods);
        Assert.Contains("PeriodicTimer..ctor(TimeSpan, TimeProvider)", methods);
    }

    private static bool UsesRealClock(MethodBase method)
        => TypesWithRealClock.Contains(method.DeclaringType) || MethodsWithRealClock.Contains($"{method.DeclaringType?.Name}.{method.Name}");

    /// <summary>
    /// True for methods like Task.Delay(TimeSpan), because there is also Task.Delay(TimeSpan, TimeProvider).
    /// </summary>
    private static bool IgnoresOverloadWithTimeProvider(MethodBase method)
    {
        var takesTime = method.GetParameters().Any(parameter => parameter.ParameterType == typeof(TimeSpan) || parameter.ParameterType == typeof(int));
        return takesTime && !TakesTimeProvider(method) && method.DeclaringType!.GetMember(method.Name).OfType<MethodBase>().Any(TakesTimeProvider);
    }

    private static bool TakesTimeProvider(MethodBase method)
        => method.GetParameters().Any(parameter => parameter.ParameterType == typeof(TimeProvider));

    private static string Describe(MethodBase method)
        => $"{method.DeclaringType?.Name}.{method.Name}({string.Join(", ", method.GetParameters().Select(parameter => parameter.ParameterType.Name))})";

    /// <summary>
    /// Returns all methods of .NET and of the libraries that Warden uses anywhere, also in lambdas and async iterators.
    /// The metadata of every DLL contains this list.
    /// </summary>
    private static List<MethodBase> GetUsedMethods()
    {
        var module = typeof(Program).Module;
        using var file = new PEReader(File.OpenRead(module.FullyQualifiedName));

        // Some methods belong to generic code. It does not matter for which types, so this uses any type.
        Type[] anyTypes = [.. Enumerable.Repeat(typeof(object), 10)];
        return [.. file.GetMetadataReader().MemberReferences
            .Select(reference => module.ResolveMember(MetadataTokens.GetToken(reference), anyTypes, anyTypes))
            .OfType<MethodBase>()];
    }
}

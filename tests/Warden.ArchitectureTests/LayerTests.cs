using ArchUnitNET.Domain;
using ArchUnitNET.Fluent;
using ArchUnitNET.Loader;
using Microsoft.AspNetCore.Mvc;
using static ArchUnitNET.Fluent.ArchRuleDefinition;
using static ArchUnitNET.Fluent.Slices.SliceRuleDefinition;

namespace Warden.ArchitectureTests;

/// <summary>
/// Checks the rules of the layers. Warden is a single project, so the compiler does not enforce them.
/// Only Program.cs and the classes in Setup know all layers and connect them.
/// </summary>
public class LayerTests
{
    private static readonly Architecture Architecture = new ArchLoader().LoadAssemblies(typeof(Program).Assembly).Build();

    /// <summary>
    /// The rules also fail if they apply to nothing, for example because a layer was renamed.
    /// </summary>
    private static void AssertNoViolations(IArchRule rule)
    {
        var violations = rule.Evaluate(Architecture).Where(result => !result.Passed).Select(result => result.Description).ToList();
        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations)); // Assert.Empty would shorten the text.
    }

    /// <summary>
    /// This also applies to libraries. OnlyDependOn would ignore them.
    /// </summary>
    private static IArchRule TypesInMayOnlyUse(string namespaces, string allowedNamespaces)
        => Types().That().ResideInNamespaceMatching(In(namespaces))
            .Should().NotDependOnAny(Types(includeReferenced: true).That().DoNotResideInNamespaceMatching(In($@"{namespaces}|{allowedNamespaces}")));

    private static string In(string namespaces) => $@"^({namespaces})(\.|$)";

    // [R]IGHT: The business logic knows no technical details, except for its state machine. Application defines what Warden
    // needs, for example IEmailNotifier, and Infrastructure implements it. Infrastructure and Api do not know each other.
    [Theory]
    [InlineData(@"Warden\.Domain", "Stateless")]
    [InlineData(@"Warden\.Application", @"Warden\.Domain|Microsoft\.Extensions")]
    [InlineData(@"Warden\.Infrastructure", @"Warden\.(Application|Domain)|Microsoft\.Extensions|Docker\.DotNet|MailKit|MimeKit|Polly|Serilog")]
    [InlineData(@"Warden\.Api", @"Warden\.(Application|Domain)|Microsoft\.(Extensions|AspNetCore)")]
    public void Layer_OnlyUsesWhatIsAllowed(string layer, string allowed)
    {
        AssertNoViolations(TypesInMayOnlyUse(layer, $"System|{allowed}"));
    }

    // [R]IGHT: Files, the network and Windows services are technical details
    [Theory]
    [InlineData(@"System\.IO")]
    [InlineData(@"System\.Net\.(Http|Sockets)")]
    [InlineData(@"System\.ServiceProcess")]
    public void OnlyInfrastructure_AccessesTheSystem(string technology)
    {
        AssertNoViolations(Types().That().ResideInNamespaceMatching(In(@"Warden\.(Domain|Application|Api)"))
            .Should().NotDependOnAny(Types(includeReferenced: true).That().ResideInNamespaceMatching(In(technology))));
    }

    // [R]IGHT: A change in the domain must not change the JSON of the API unnoticed
    [Fact]
    public void ApiContracts_DoNotUseOtherTypesOfWarden()
    {
        AssertNoViolations(TypesInMayOnlyUse(@"Warden\.Api\.Contracts", "System"));
    }

    // [R]IGHT: All controllers are in the same place
    [Fact]
    public void Controllers_AreInTheApiLayer()
    {
        AssertNoViolations(Classes().That().AreAssignableTo(typeof(ControllerBase))
            .Should().Be(Classes().That().ResideInNamespace("Warden.Api.Controllers").And().HaveNameEndingWith("Controller")));
    }

    // [R]IGHT: Cycles make it impossible to understand, test or replace a part on its own
    [Fact]
    public void Namespaces_HaveNoCycles()
    {
        AssertNoViolations(Slices().Matching("Warden.(**)").Should().BeFreeOfCycles());
    }

    // [C]ROSS-CHECK: Otherwise, the rules would not apply to a class in a new or a misspelled namespace
    [Fact]
    public void AllTypes_BelongToALayerOrToTheSetup()
    {
        AssertNoViolations(Types().That().AreNot(typeof(Program))
            .Should().ResideInNamespaceMatching(In(@"Warden\.(Api|Application|Domain|Infrastructure|Setup)")));
    }

    // [C]ROSS-CHECK: Setup may use every layer, so it only registers services. Everything else belongs to a layer.
    [Fact]
    public void Setup_OnlyContainsStaticClasses()
    {
        var types = typeof(Program).Assembly.GetTypes().Where(type => type is { Namespace: "Warden.Setup", IsNested: false }).ToList();

        Assert.NotEmpty(types);
        Assert.All(types, type => Assert.True(type is { IsAbstract: true, IsSealed: true }, $"{type.Name} is not static."));
    }

    // [C]ROSS-CHECK: ArchUnitNET does not see the code of async iterators, so it would not find their violations.
    // The compiler creates a class for each of them, and this class implements IAsyncEnumerable.
    [Fact]
    public void AsyncIterators_AreNotUsed()
    {
        Assert.DoesNotContain(typeof(Program).Assembly.GetTypes(), type => type.GetInterfaces()
            .Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IAsyncEnumerable<>)));
    }
}

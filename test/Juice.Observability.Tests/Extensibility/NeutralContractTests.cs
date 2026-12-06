using System.Reflection;
using System.Text.RegularExpressions;
using Juice.Observability.Extensibility;

namespace Juice.Observability.Tests.Extensibility;

/// <summary>Rule N: the shared contracts name no AI. The kind <c>"ai"</c> is a string value; no type or member carries the word.</summary>
public sealed partial class NeutralContractTests
{
    private static readonly string[] Banned = ["Ai", "AI", "Llm", "LLM", "Model", "Prompt"];

    // Phase 5's gateway is the one planned name.
    private static readonly HashSet<string> Allowed = ["IAiGateway"];

    // Framework overrides keep the framework's name (ModuleData.cs: OnModelCreating).
    private static readonly HashSet<string> Overrides = ["OnModelCreating"];

    [GeneratedRegex("[A-Z]+(?![a-z])|[A-Z]?[a-z0-9]+")]
    private static partial Regex Tokens();

    private static IEnumerable<string> Offending(Assembly assembly, Func<Type, IEnumerable<string>>? extra = null)
    {
        foreach (var type in assembly.GetTypes())
        {
            var names = new List<string> { type.Name };
            names.AddRange(type.GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
                .Where(m => m is not ConstructorInfo && !m.Name.StartsWith('<') && !Overrides.Contains(m.Name)).Select(m => m.Name));
            names.AddRange(type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
                .SelectMany(m => m.GetParameters().Select(p => p.Name ?? "")));
            foreach (var name in names.Concat(extra?.Invoke(type) ?? []).Where(n => !Allowed.Contains(n)))
            {
                if (Tokens().Matches(name).Select(m => m.Value).Intersect(Banned).Any())
                {
                    yield return $"{type.FullName}: {name}";
                }
            }
        }
    }

    private static readonly Assembly Contracts = typeof(IObservabilityModule).Assembly;

    [Fact]
    public void Extensibility_has_no_ai_names_or_meai_reference()
    {
        Assert.Empty(Offending(Contracts));
        Assert.DoesNotContain(Contracts.GetReferencedAssemblies(), a => a.Name!.StartsWith("Microsoft.Extensions.AI", StringComparison.Ordinal));
    }

    /// <summary>The guard itself: a type that names AI makes the same check fail, so it can't pass by looking at nothing.</summary>
    [Fact]
    public void Guard_flags_an_ai_type_and_member()
    {
        Assert.Contains(Offending(typeof(AiThing).Assembly).Where(o => o.Contains("AiThing")), o => o.EndsWith(": AiThing"));
        Assert.Contains(Offending(typeof(AiThing).Assembly), o => o.EndsWith(": PromptText"));
        Assert.DoesNotContain(Offending(typeof(AiThing).Assembly), o => o.Contains("Maintain") || o.Contains("Detail"));
    }

    public sealed class AiThing
    {
        public string PromptText => "";

        public string Maintain() => "";

        public string Detail => "";
    }
}

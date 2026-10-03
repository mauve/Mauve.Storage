using Xunit.Abstractions;
using Xunit.Sdk;

namespace Mauve.Storage.TestSupport;

[AttributeUsage(AttributeTargets.Method)]
[TraitDiscoverer("Mauve.Storage.TestSupport.FeatureTraitDiscoverer", "Mauve.Storage.TestSupport")]
internal sealed class FeatureFactAttribute : FactAttribute, ITraitAttribute
{
    public FeatureFactAttribute(string feature, params string[] requirements)
    {
        FeatureMetadata.Validate(feature, requirements);
        Feature = feature;
        Requirements = [.. requirements];
    }

    public string Feature { get; }

    public IReadOnlyList<string> Requirements { get; }

    /// <summary>Environment lanes the test needs; when one is unavailable the test is reported as skipped.</summary>
    public StorageTestLane Requires { get; set; }

    public override string? Skip
    {
        get => base.Skip ?? StorageTestEnvironment.SkipReason(Requires);
        set => base.Skip = value;
    }
}

[AttributeUsage(AttributeTargets.Method)]
[TraitDiscoverer("Mauve.Storage.TestSupport.FeatureTraitDiscoverer", "Mauve.Storage.TestSupport")]
internal sealed class FeatureTheoryAttribute : TheoryAttribute, ITraitAttribute
{
    public FeatureTheoryAttribute(string feature, params string[] requirements)
    {
        FeatureMetadata.Validate(feature, requirements);
        Feature = feature;
        Requirements = [.. requirements];
    }

    public string Feature { get; }

    public IReadOnlyList<string> Requirements { get; }

    /// <summary>Environment lanes the test needs; when one is unavailable the test is reported as skipped.</summary>
    public StorageTestLane Requires { get; set; }

    public override string? Skip
    {
        get => base.Skip ?? StorageTestEnvironment.SkipReason(Requires);
        set => base.Skip = value;
    }
}

internal sealed class FeatureTraitDiscoverer : ITraitDiscoverer
{
    public IEnumerable<KeyValuePair<string, string>> GetTraits(IAttributeInfo traitAttribute)
    {
        ArgumentNullException.ThrowIfNull(traitAttribute);

        var arguments = traitAttribute.GetConstructorArguments().ToArray();
        if (arguments.Length == 0 || arguments[0] is not string feature)
        {
            throw new ArgumentException(
                "[MF-GOV-0005] Feature test metadata must provide an owning feature as its first constructor argument.",
                nameof(traitAttribute));
        }

        var requirements = ReadRequirements(arguments);
        FeatureMetadata.Validate(feature, requirements);

        yield return new("Feature", feature);
        foreach (var requirement in requirements)
        {
            yield return new("Requirement", requirement);
        }
    }

    private static string[] ReadRequirements(object[] arguments)
    {
        if (arguments.Length == 1)
        {
            return [];
        }

        if (arguments.Length == 2 && arguments[1] is IEnumerable<string> requirementArray)
        {
            return [.. requirementArray];
        }

        var requirements = new List<string>(arguments.Length - 1);
        foreach (var argument in arguments.Skip(1))
        {
            if (argument is string requirement)
            {
                requirements.Add(requirement);
                continue;
            }

            if (argument is IEnumerable<object> boxedRequirements)
            {
                requirements.AddRange(boxedRequirements.Cast<string>());
                continue;
            }

            throw new ArgumentException(
                "[MF-GOV-0005] Feature test requirement constructor arguments must be strings.",
                nameof(arguments));
        }

        return [.. requirements];
    }
}

internal static class FeatureMetadata
{
    public static void Validate(string feature, IReadOnlyList<string> requirements)
    {
        ArgumentNullException.ThrowIfNull(feature);
        ArgumentNullException.ThrowIfNull(requirements);

        if (!IsFeatureId(feature))
        {
            throw new ArgumentException(
                $"[MF-GOV-0005] Feature '{feature}' must use the exact format FEAT-NN.",
                nameof(feature));
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var requirement in requirements)
        {
            if (requirement is null)
            {
                throw new ArgumentException(
                    "[MF-GOV-0005] Requirement IDs cannot be null.",
                    nameof(requirements));
            }

            if (!IsRequirementId(requirement))
            {
                throw new ArgumentException(
                    $"[MF-GOV-0005] Requirement '{requirement}' must use the exact format FEAT-NN-NNN.",
                    nameof(requirements));
            }

            if (!requirement.AsSpan(0, feature.Length).SequenceEqual(feature))
            {
                throw new ArgumentException(
                    $"[MF-GOV-0005] Requirement '{requirement}' does not belong to owning feature '{feature}'.",
                    nameof(requirements));
            }

            if (!seen.Add(requirement))
            {
                throw new ArgumentException(
                    $"[MF-GOV-0005] Requirement '{requirement}' is listed more than once.",
                    nameof(requirements));
            }
        }
    }

    private static bool IsFeatureId(string value) =>
        value.Length == 7 &&
        value.StartsWith("FEAT-", StringComparison.Ordinal) &&
        char.IsAsciiDigit(value[5]) &&
        char.IsAsciiDigit(value[6]);

    private static bool IsRequirementId(string value) =>
        value.Length == 11 &&
        IsFeatureId(value[..7]) &&
        value[7] == '-' &&
        char.IsAsciiDigit(value[8]) &&
        char.IsAsciiDigit(value[9]) &&
        char.IsAsciiDigit(value[10]);
}

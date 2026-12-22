using System.Text.RegularExpressions;
using ArturRios.Fortuna.WebApi.Configuration;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Fortuna.WebApi.Tests;

/// <summary>
///     docker-compose.yml hands the container only the settings it lists, so a setting an env file sets but the
///     compose file leaves out never reaches the API: the deploy reads it and the API runs on its default.
/// </summary>
public sealed partial class DockerComposeSettingsTests
{
    [UnitFact]
    public void GivenTheEnvExamples_WhenTheComposeFileIsRead_ThenEverySettingTheySetIsForwarded()
    {
        var root = CommittedOpenApiDocument.RepositoryRoot();
        var compose = File.ReadAllText(Path.Combine(root, "docker-compose.yml"));
        var forwarded = ForwardedSetting().Matches(compose).Select(match => match.Groups[1].Value).ToHashSet();

        var examples = Directory.GetFiles(Path.Combine(root, "docker"), "*.env.example");
        Assert.NotEmpty(examples);

        var missing = examples
            .SelectMany(File.ReadAllLines)
            .Select(line => ExampleSetting().Match(line))
            .Where(match => match.Success)
            .Select(match => match.Groups[1].Value)
            .Where(name => !FortunaOptions.RetiredVariables.Contains(name))
            .Where(name => !forwarded.Contains(name))
            .Distinct()
            .Order(StringComparer.Ordinal)
            .ToList();

        Assert.True(missing.Count == 0, "docker-compose.yml does not forward: " + string.Join(", ", missing));
    }

    [GeneratedRegex(@"^\s+(FORTUNA_[A-Z0-9_]+):", RegexOptions.Multiline)]
    private static partial Regex ForwardedSetting();

    [GeneratedRegex(@"^\s*#?\s*(FORTUNA_[A-Z0-9_]+)=")]
    private static partial Regex ExampleSetting();
}

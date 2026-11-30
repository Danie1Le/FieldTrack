using YamlDotNet.RepresentationModel;

namespace FieldTrack.UnitTests;

public sealed class ComposeOllamaTests
{
    private readonly YamlMappingNode _services = Services();

    [Fact]
    public void Ollama_is_an_optional_profile_that_nothing_else_needs()
    {
        // Spec #182: the documented default is Ollama on the host, so `docker compose up` and CI must not start or wait for it.
        var ollama = (YamlMappingNode)_services["ollama"];

        Scalars(ollama["profiles"]).ShouldBe(["ollama"]);
        // Ollama on the host already holds port 11434; the API reaches this one on the compose network.
        ollama.Children.Keys.ShouldNotContain(new YamlScalarNode("ports"));
        foreach (var (name, service) in _services.Children)
        {
            DependsOn((YamlMappingNode)service).ShouldNotContain("ollama", $"{name} must not depend on the optional ollama service");
        }
    }

    [Fact]
    public void Ollama_reserves_an_NVIDIA_GPU()
    {
        // An 8B model on the CPU is too slow for Ask's time limit; the profile exists to use the GPU.
        var deploy = (YamlMappingNode)((YamlMappingNode)_services["ollama"])["deploy"];
        var devices = (YamlSequenceNode)((YamlMappingNode)((YamlMappingNode)deploy["resources"])["reservations"])["devices"];

        var device = (YamlMappingNode)devices.Children.ShouldHaveSingleItem();
        ((YamlScalarNode)device["driver"]).Value.ShouldBe("nvidia");
        ((YamlScalarNode)device["count"]).Value.ShouldBe("all");
        Scalars(device["capabilities"]).ShouldBe(["gpu"]);
    }

    /// <summary>The services a service depends on, from either compose form: a list of names or a map keyed by name.</summary>
    private static IEnumerable<string?> DependsOn(YamlMappingNode service) =>
        service.Children.TryGetValue("depends_on", out var dependsOn)
            ? dependsOn switch
            {
                YamlSequenceNode names => Scalars(names),
                YamlMappingNode byName => byName.Children.Keys.Select(key => ((YamlScalarNode)key).Value),
                _ => throw new InvalidOperationException($"Unexpected depends_on: {dependsOn.NodeType}"),
            }
            : [];

    private static IEnumerable<string?> Scalars(YamlNode sequence) =>
        ((YamlSequenceNode)sequence).Children.Select(child => ((YamlScalarNode)child).Value);

    private static YamlMappingNode Services()
    {
        using var compose = File.OpenText(Path.Combine(AppContext.BaseDirectory, "docker-compose.yml"));
        var yaml = new YamlStream();
        yaml.Load(compose);
        return (YamlMappingNode)((YamlMappingNode)yaml.Documents[0].RootNode)["services"];
    }
}

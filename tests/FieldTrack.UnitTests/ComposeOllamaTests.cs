using YamlDotNet.RepresentationModel;

namespace FieldTrack.UnitTests;

public sealed class ComposeOllamaTests
{
    [Fact]
    public void Ollama_is_an_optional_profile_that_nothing_else_needs()
    {
        // Spec #182: the documented default is Ollama on the host, so `docker compose up` and CI must not start or wait for it.
        using var compose = File.OpenText(Path.Combine(AppContext.BaseDirectory, "docker-compose.yml"));
        var yaml = new YamlStream();
        yaml.Load(compose);
        var services = (YamlMappingNode)((YamlMappingNode)yaml.Documents[0].RootNode)["services"];

        var ollama = (YamlMappingNode)services["ollama"];

        ((YamlSequenceNode)ollama["profiles"]).Children.Select(profile => ((YamlScalarNode)profile).Value).ShouldBe(["ollama"]);
        // Ollama on the host already holds port 11434; the API reaches this one on the compose network.
        ollama.Children.Keys.ShouldNotContain(new YamlScalarNode("ports"));
        services.Children.Values.OfType<YamlMappingNode>()
            .Where(service => service.Children.ContainsKey("depends_on"))
            .Select(service => service["depends_on"].ToString())
            .ShouldAllBe(dependencies => !dependencies.Contains("ollama"));
    }
}

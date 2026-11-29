using FieldTrack.Simulator;
using FieldTrack.Simulator.Bench;

namespace FieldTrack.UnitTests;

public sealed class AskRecordingTests
{
    private const string A = "11111111-1111-1111-1111-111111111111";
    private const string B = "22222222-2222-2222-2222-222222222222";
    private const string C = "33333333-3333-3333-3333-333333333333";
    private const string D = "44444444-4444-4444-4444-444444444444";

    [Fact]
    public void Tool_results_from_a_fresh_stack_match_the_recording_although_every_id_is_new()
    {
        AskRecording.SameToolResults(
            [$$"""[{"id":"{{A}}","group":"{{B}}"}]""", $$"""[{"id":"{{B}}"}]"""],
            [$$"""[{"id":"{{C}}","group":"{{D}}"}]""", $$"""[{"id":"{{D}}"}]"""]).ShouldBeTrue();
    }

    [Fact]
    public void Tool_results_that_share_ids_differently_do_not_match_the_recording()
    {
        // Recorded: the Asset is in the listed group. Live: in another one.
        AskRecording.SameToolResults(
            [$$"""[{"id":"{{A}}","group":"{{B}}"}]""", $$"""[{"id":"{{B}}"}]"""],
            [$$"""[{"id":"{{C}}","group":"{{D}}"}]""", $$"""[{"id":"{{C}}"}]"""]).ShouldBeFalse();
    }

    [Fact]
    public void Tool_results_with_other_values_do_not_match_the_recording()
    {
        AskRecording.SameToolResults([$$"""[{"id":"{{A}}","name":"Haul truck 1"}]"""], [$$"""[{"id":"{{C}}","name":"Haul truck 9"}]"""]).ShouldBeFalse();
    }

    [Theory]
    [InlineData(null, false, "http://127.0.0.1:5099/")]
    [InlineData(null, true, "http://127.0.0.1:5099/")]
    [InlineData("http://localhost:6000", true, "http://localhost:6000/")]
    [InlineData("http://[::1]:6000", true, "http://[::1]:6000/")]
    [InlineData("http://0.0.0.0:5099", false, "http://0.0.0.0:5099/")]
    public void The_stand_in_model_listens_on_loopback_unless_a_replay_is_given_another_address(string? listen, bool recording, string expected)
    {
        AskBench.ModelListen(listen, recording).ToString().ShouldBe(expected);
    }

    [Theory]
    [InlineData("http://0.0.0.0:5099", true)]
    [InlineData("http://192.168.1.20:5099", true)]
    [InlineData("https://127.0.0.1:5099", false)]
    [InlineData("127.0.0.1:5099", false)]
    public void A_recording_refuses_an_address_off_loopback_because_it_forwards_to_the_model_unauthenticated(string listen, bool recording)
    {
        Should.Throw<SimulatorException>(() => AskBench.ModelListen(listen, recording)).Message.ShouldContain("--model-listen");
    }
}

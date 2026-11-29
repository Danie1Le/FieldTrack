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
}

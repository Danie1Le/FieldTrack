using FieldTrack.Api.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace FieldTrack.Api.Ask;

/// <summary>
/// Ask FieldTrack (spec #182): a signed-in user's question about the fleet, answered by an agent that reads FieldTrack
/// through the MCP server's read-only tools. Every role asks, the Demo Operator included.
/// </summary>
[ApiController]
[Authorize(Policy = Policies.Read)]
[Route("ask")]
public sealed class AskController(IOptions<AskOptions> options) : ControllerBase
{
    /// <summary>Whether Ask is on (the dashboard shows its panel only then), with its limits.</summary>
    [HttpGet("status")]
    public AskStatusResponse Status()
    {
        var ask = options.Value;
        return new(ask.Enabled, ask.MaxToolCalls, ask.TimeLimitSeconds, ask.RequestsPerMinute, AskRequest.MaxMessages, AskMessage.MaxLength);
    }

    /// <summary>Answers the last message of the conversation, with the tool calls the agent made; with <c>tools: false</c>, without tools.</summary>
    /// <response code="400">An empty conversation, one that does not end with the user's question, or an unknown role.</response>
    /// <response code="404">Ask is off: no model is configured.</response>
    /// <response code="422">The agent reached the tool call cap without an answer.</response>
    /// <response code="429">The user asked too many questions this minute.</response>
    /// <response code="502">The model or the MCP server could not be reached.</response>
    /// <response code="504">The agent reached the time limit without an answer.</response>
    [HttpPost]
    [EnableRateLimiting(AskServiceCollectionExtensions.AskRateLimit)]
    [ProducesResponseType<AskResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType(StatusCodes.Status502BadGateway)]
    [ProducesResponseType(StatusCodes.Status504GatewayTimeout)]
    public async Task<ActionResult<AskResponse>> Ask(AskRequest request, CancellationToken cancellationToken)
    {
        if (!options.Value.Enabled)
        {
            return Problem("Ask is off: no model is configured.", statusCode: StatusCodes.Status404NotFound);
        }

        // [Required] on the members skips a null element, which JSON allows in an array.
        if (request.Messages!.Contains(null!) || request.Messages![^1] is not { Role: AskRole.User })
        {
            ModelState.AddModelError(nameof(request.Messages), "The conversation must end with the user's question, and hold no empty message.");
            return ValidationProblem(ModelState);
        }

        try
        {
            // Resolved only when Ask is on: the model client needs its configured endpoint.
            return await HttpContext.RequestServices.GetRequiredService<AskAgent>().AskAsync(request.Messages, request.Tools, cancellationToken);
        }
        catch (AskStoppedException stopped)
        {
            return Problem(stopped.Message, statusCode: stopped.StatusCode);
        }
    }
}

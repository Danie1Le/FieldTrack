using System.ComponentModel.DataAnnotations;

namespace FieldTrack.Mcp;

/// <summary>
/// Where the REST API is and the Demo Operator account the MCP server reads it as (spec #182). The credentials use the
/// same keys as the API's demo mode, so one pair of settings configures both services.
/// </summary>
internal sealed class FieldTrackApiOptions
{
    /// <summary>Configuration key for the API's address, such as <c>http://api:8080/</c>.</summary>
    public const string BaseAddressKey = "FieldTrackApi:BaseAddress";

    /// <summary>Configuration key for the Demo Operator's email (the API's demo mode key).</summary>
    public const string EmailKey = "FIELDTRACK_DEMO_EMAIL";

    /// <summary>Configuration key for the Demo Operator's password (the API's demo mode key).</summary>
    public const string PasswordKey = "FIELDTRACK_DEMO_PASSWORD";

    /// <summary>The API's address, always ending in a slash so relative paths keep any path prefix.</summary>
    [Required]
    public Uri? BaseAddress { get; set; }

    /// <summary>The Demo Operator's email.</summary>
    [Required]
    public string? Email { get; set; }

    /// <summary>The Demo Operator's password; never logged.</summary>
    [Required]
    public string? Password { get; set; }

    /// <summary>Reads the options from their keys.</summary>
    public static void Bind(FieldTrackApiOptions options, IConfiguration configuration)
    {
        var baseAddress = configuration[BaseAddressKey];
        options.BaseAddress = string.IsNullOrEmpty(baseAddress) ? null : new Uri(baseAddress.EndsWith('/') ? baseAddress : baseAddress + "/");
        options.Email = configuration[EmailKey];
        options.Password = configuration[PasswordKey];
    }
}

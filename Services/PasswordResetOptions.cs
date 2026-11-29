namespace HospitalManagement.Api.Services;

/// <summary>Settings for "forgot password" (configuration section "PasswordReset").</summary>
public class PasswordResetOptions
{
    public const string SectionName = "PasswordReset";
    public const int DefaultTokenMinutes = 30;
    public const int DefaultCooldownSeconds = 60;

    /// <summary>How long a reset link works.</summary>
    public int TokenMinutes { get; set; } = DefaultTokenMinutes;

    /// <summary>
    /// At most one reset e-mail per account in this time, so the form cannot be used to flood someone's inbox. Requests inside the window
    /// get the same neutral answer and send nothing.
    /// </summary>
    public int CooldownSeconds { get; set; } = DefaultCooldownSeconds;

    /// <summary>
    /// The public address of the web app, used to build the link in the e-mail (for example https://hms.example.com). It comes from
    /// configuration, NEVER from the request's Host or Origin headers: those can be forged to poison the link. When empty, the first
    /// <c>Cors:AllowedOrigins</c> entry is used.
    /// </summary>
    public string? ResetPageBaseUrl { get; set; }

    public TimeSpan TokenLifetime => TimeSpan.FromMinutes(TokenMinutes is >= 5 and <= 1440 ? TokenMinutes : DefaultTokenMinutes);

    public TimeSpan RequestCooldown => TimeSpan.FromSeconds(CooldownSeconds is >= 0 and <= 3600 ? CooldownSeconds : DefaultCooldownSeconds);

    /// <summary>The validated base address without a trailing slash, or null when none is usable (then no reset e-mail can be sent).</summary>
    public string? BaseUrl =>
        Uri.TryCreate(ResetPageBaseUrl?.Trim(), UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            ? uri.GetLeftPart(UriPartial.Path).TrimEnd('/')
            : null;
}

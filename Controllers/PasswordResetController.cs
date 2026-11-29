using HospitalManagement.Api.DTOs;
using HospitalManagement.Api.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace HospitalManagement.Api.Controllers;

/// <summary>Forgotten password, for every account. Anonymous by nature, so both endpoints are rate limited per client IP.</summary>
[ApiController]
[Route("api/auth")]
public class PasswordResetController(IPasswordResetService passwordReset) : ControllerBase
{
    /// <summary>The one answer to every request, whether or not the e-mail belongs to an account.</summary>
    public const string NeutralMessage =
        "If an account exists for that e-mail address, we have sent a link to reset its password. Check your inbox and spam folder; the link expires soon.";

    [AllowAnonymous]
    [EnableRateLimiting(PasswordResetRateLimits.Request)]
    [HttpPost("forgot-password")]
    [ProducesResponseType(typeof(ApiResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse), StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> ForgotPassword(ForgotPasswordRequest request, CancellationToken cancellationToken)
    {
        await passwordReset.RequestResetAsync(request.Email, HttpContext.Connection.RemoteIpAddress?.ToString(), cancellationToken);
        return Ok(ApiResponse.Ok(NeutralMessage));
    }

    [AllowAnonymous]
    [EnableRateLimiting(PasswordResetRateLimits.Confirm)]
    [HttpPost("reset-password")]
    [ProducesResponseType(typeof(ApiResponse<PasswordResetResultDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiResponse), StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> ResetPassword(ResetPasswordRequest request, CancellationToken cancellationToken)
    {
        var result = await passwordReset.ResetAsync(request, HttpContext.Connection.RemoteIpAddress?.ToString(), cancellationToken);
        return Ok(ApiResponse<PasswordResetResultDto>.Ok(result, "Your password has been updated. Please sign in with your new password."));
    }
}

public static class PasswordResetRateLimits
{
    public const string Request = "password-reset-request";
    public const string Confirm = "password-reset-confirm";
}

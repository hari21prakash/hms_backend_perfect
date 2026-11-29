using HospitalManagement.Api.DTOs;

namespace HospitalManagement.Api.Interfaces;

public interface IPasswordResetService
{
    /// <summary>
    /// Sends a reset link when the e-mail belongs to an active account. Returns normally in EVERY case (unknown address, inactive account,
    /// cooldown, e-mail trouble) so the caller can give one neutral answer and the endpoint cannot be used to discover accounts.
    /// </summary>
    Task RequestResetAsync(string email, string? ipAddress, CancellationToken cancellationToken);

    /// <summary>Sets a new password for the account the token belongs to. Throws a validation error for a bad, used or expired token.</summary>
    Task<PasswordResetResultDto> ResetAsync(ResetPasswordRequest request, string? ipAddress, CancellationToken cancellationToken);
}

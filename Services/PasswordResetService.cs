using System.Security.Cryptography;
using System.Text;
using HospitalManagement.Api.Data;
using HospitalManagement.Api.DTOs;
using HospitalManagement.Api.Exceptions;
using HospitalManagement.Api.Helpers;
using HospitalManagement.Api.Interfaces;
using HospitalManagement.Api.Models;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace HospitalManagement.Api.Services;

/// <summary>
/// "Forgot password" for every account (patients and all staff roles share one flow: the e-mail identifies the account, so the sign-in
/// page the person came from does not matter).
/// <list type="bullet">
/// <item>The token is 256 random bits, valid for <see cref="PasswordResetOptions.TokenMinutes"/> minutes, usable once, and only its SHA-256 hash is stored.</item>
/// <item>A new request replaces the previous token, so only the newest link works.</item>
/// <item>Resetting signs the account out everywhere (all refresh tokens are revoked) and does not sign anyone in.</item>
/// <item>Whether an account exists is never revealed: requests for unknown or inactive accounts do nothing and answer exactly the same.</item>
/// </list>
/// </summary>
public class PasswordResetService(
    AppDbContext dbContext,
    IEmailQueue emailQueue,
    IOptions<PasswordResetOptions> options,
    TimeProvider? timeProvider = null,
    ILogger<PasswordResetService>? logger = null) : IPasswordResetService
{
    private const string PatientRoleName = "Patient";

    private DateTime Now() => (timeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime;

    public async Task RequestResetAsync(string email, string? ipAddress, CancellationToken cancellationToken)
    {
        var normalized = email.Trim().ToLowerInvariant();
        var user = await dbContext.Users.Include(candidate => candidate.Role)
            .SingleOrDefaultAsync(candidate => candidate.Email == normalized, cancellationToken);
        if (user is null || !user.IsActive) return;                         // same silent outcome as success

        var settings = options.Value;
        var baseUrl = settings.BaseUrl;
        if (baseUrl is null)
        {
            logger?.LogError("A password reset was requested but no web address is configured. Set \"PasswordReset:ResetPageBaseUrl\" (or \"Cors:AllowedOrigins\").");
            return;
        }

        var now = Now();
        // The previous link was issued at (expiry - lifetime). Inside the cooldown, send nothing and keep that link working.
        if (user.PasswordResetExpiresAt is { } previousExpiry && previousExpiry - settings.TokenLifetime > now - settings.RequestCooldown) return;

        var token = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        user.PasswordResetTokenHash = HashToken(token);
        user.PasswordResetExpiresAt = now + settings.TokenLifetime;
        AuditWriter.Stage(dbContext, new AuditActor(user.Id, user.Email, user.Role.Name, ipAddress), "PasswordResetRequested", nameof(User), user.Id.ToString(),
            "A password reset link was requested for this account.");
        await dbContext.SaveChangesAsync(cancellationToken);

        // The token travels in the URL fragment (#t=...): browsers never send a fragment to a server, so it cannot end up in access
        // logs or Referer headers.
        var link = $"{baseUrl}/reset-password#t={token}";
        var loginUrl = baseUrl + (user.Role.Name == PatientRoleName ? "/login" : "/staff/login");
        if (!emailQueue.TryEnqueue(BuildMessage(user, link, loginUrl, settings.TokenLifetime)))
            logger?.LogError("The e-mail queue is full, so a password reset e-mail for user {UserId} was not queued.", user.Id);
    }

    public async Task<PasswordResetResultDto> ResetAsync(ResetPasswordRequest request, string? ipAddress, CancellationToken cancellationToken)
    {
        // Check the password first so a person with a valid link is told about a weak password without the link being spent.
        if (string.IsNullOrWhiteSpace(request.NewPassword) || request.NewPassword.Length < 12)
            throw new RequestValidationException("Password must be at least 12 characters.");
        if (Encoding.UTF8.GetByteCount(request.NewPassword) > 72)
            throw new RequestValidationException("Password must be no more than 72 UTF-8 bytes.");
        if (!string.Equals(request.NewPassword, request.ConfirmPassword, StringComparison.Ordinal))
            throw new RequestValidationException("The passwords do not match.");

        var invalid = new RequestValidationException("This reset link is invalid or has expired. Please request a new one.");
        var token = request.Token?.Trim();
        if (string.IsNullOrEmpty(token) || token.Length > 200) throw invalid;

        var hash = HashToken(token);
        var user = await dbContext.Users.Include(candidate => candidate.Role)
            .SingleOrDefaultAsync(candidate => candidate.PasswordResetTokenHash == hash, cancellationToken);
        var now = Now();
        if (user is null || !user.IsActive || user.PasswordResetExpiresAt is not { } expiresAt || expiresAt <= now) throw invalid;

        if (BCrypt.Net.BCrypt.Verify(request.NewPassword, user.PasswordHash))
            throw new RequestValidationException("Your new password must be different from your current one.");

        user.PasswordHash = BCrypt.Net.BCrypt.HashPassword(request.NewPassword);
        user.PasswordResetTokenHash = null;                                  // single use
        user.PasswordResetExpiresAt = null;

        // Sign the account out everywhere: whoever had the old password (or a stolen session) must start again.
        var sessions = await dbContext.RefreshTokens.Where(refresh => refresh.UserId == user.Id && refresh.RevokedAt == null).ToListAsync(cancellationToken);
        foreach (var session in sessions) session.RevokedAt = now;

        AuditWriter.Stage(dbContext, new AuditActor(user.Id, user.Email, user.Role.Name, ipAddress), "PasswordReset", nameof(User), user.Id.ToString(),
            $"The password was reset with an e-mailed link; {sessions.Count} active session(s) were signed out.");
        await dbContext.SaveChangesAsync(cancellationToken);
        logger?.LogInformation("Password reset completed for user {UserId}", user.Id);

        return new PasswordResetResultDto(user.Role.Name == PatientRoleName ? "patient" : "staff");
    }

    private static EmailMessage BuildMessage(User user, string link, string loginUrl, TimeSpan lifetime)
    {
        var minutes = (int)Math.Round(lifetime.TotalMinutes);
        var body = string.Join(Environment.NewLine,
            $"Hello {user.FirstName},",
            string.Empty,
            $"We received a request to reset the password for your Hospital Management System account ({user.Email}).",
            string.Empty,
            $"To choose a new password, open this link. It works once and expires in {minutes} minutes:",
            link,
            string.Empty,
            "If you did not ask for this, you can ignore this message. Your password will not change.",
            string.Empty,
            $"After resetting, sign in here: {loginUrl}");
        return new EmailMessage(user.Email, "Reset your Hospital Management System password", body);
    }

    private static string HashToken(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}

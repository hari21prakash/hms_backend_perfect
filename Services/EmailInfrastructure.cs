using System.Net;
using System.Net.Mail;
using System.Threading.Channels;
using Microsoft.Extensions.Options;

namespace HospitalManagement.Api.Services;

/// <summary>A plain-text e-mail. Kept deliberately small: the system only sends transactional messages (for now, password resets).</summary>
public sealed record EmailMessage(string To, string Subject, string TextBody);

public interface IEmailSender
{
    Task SendAsync(EmailMessage message, CancellationToken cancellationToken);
}

/// <summary>SMTP settings (configuration section "Email"). Leave <see cref="Host"/> empty to run without e-mail (development).</summary>
public class EmailOptions
{
    public const string SectionName = "Email";

    public string? Host { get; set; }
    public int Port { get; set; } = 587;
    /// <summary>STARTTLS/SSL. Keep it on for any real mail server.</summary>
    public bool UseSsl { get; set; } = true;
    public string? Username { get; set; }
    public string? Password { get; set; }
    public string FromAddress { get; set; } = "no-reply@hospital.local";
    public string FromName { get; set; } = "Hospital Management System";
}

/// <summary>Sends through an SMTP server. Used only when <c>Email:Host</c> is configured.</summary>
public sealed class SmtpEmailSender(IOptions<EmailOptions> options) : IEmailSender
{
    public async Task SendAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        using var client = new SmtpClient(settings.Host, settings.Port)
        {
            EnableSsl = settings.UseSsl,
            DeliveryMethod = SmtpDeliveryMethod.Network,
            Timeout = 15_000,
        };
        if (!string.IsNullOrWhiteSpace(settings.Username))
            client.Credentials = new NetworkCredential(settings.Username, settings.Password);

        using var mail = new MailMessage { From = new MailAddress(settings.FromAddress, settings.FromName), Subject = message.Subject, Body = message.TextBody, IsBodyHtml = false };
        mail.To.Add(message.To);
        await client.SendMailAsync(mail, cancellationToken);
    }
}

/// <summary>
/// Used when no SMTP server is configured. In Development it writes the whole message (including the reset link) to the log so the flow
/// can be tried without a mail server. Anywhere else it never logs the body, because the body contains a working reset link.
/// </summary>
public sealed class LoggingEmailSender(IHostEnvironment environment, ILogger<LoggingEmailSender> logger) : IEmailSender
{
    public Task SendAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        if (environment.IsDevelopment())
            logger.LogInformation("E-mail is not configured, so this message was NOT sent. To: {To}{NewLine}Subject: {Subject}{NewLine}{Body}",
                message.To, Environment.NewLine, message.Subject, message.TextBody);
        else
            logger.LogWarning("E-mail is not configured (set the \"Email\" settings), so a message to {To} was NOT sent.", Mask(message.To));
        return Task.CompletedTask;
    }

    public static string Mask(string address)
    {
        var at = address.IndexOf('@');
        return at <= 1 ? "***" : $"{address[0]}***{address[at..]}";
    }
}

/// <summary>
/// Hands messages to a background sender, so a request never waits for (or reveals the speed of) the mail server.
/// A full queue refuses the message instead of growing without limit.
/// </summary>
public interface IEmailQueue
{
    bool TryEnqueue(EmailMessage message);
}

public sealed class ChannelEmailQueue : IEmailQueue
{
    public const int Capacity = 500;

    private readonly Channel<EmailMessage> _channel = Channel.CreateBounded<EmailMessage>(
        new BoundedChannelOptions(Capacity) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true });

    public bool TryEnqueue(EmailMessage message) => _channel.Writer.TryWrite(message);

    public ChannelReader<EmailMessage> Reader => _channel.Reader;
}

/// <summary>Sends queued e-mails, retrying a failed delivery twice. A failure is logged (never with the message body) and never crashes the host.</summary>
public sealed class EmailDispatchService(ChannelEmailQueue queue, IEmailSender sender, ILogger<EmailDispatchService> logger) : BackgroundService
{
    private const int Attempts = 3;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("E-mail sending: {Mode}", sender is SmtpEmailSender ? "SMTP" : "not configured (messages are not delivered)");
        try
        {
            await foreach (var message in queue.Reader.ReadAllAsync(stoppingToken))
                await DeliverAsync(message, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // shutting down
        }
    }

    private async Task DeliverAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt <= Attempts; attempt++)
        {
            try
            {
                await sender.SendAsync(message, cancellationToken);
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Sending an e-mail to {To} failed (attempt {Attempt} of {Attempts})", LoggingEmailSender.Mask(message.To), attempt, Attempts);
                if (attempt < Attempts) await Task.Delay(TimeSpan.FromSeconds(attempt * 5), cancellationToken);
            }
        }
        logger.LogError("Giving up sending an e-mail to {To} after {Attempts} attempts", LoggingEmailSender.Mask(message.To), Attempts);
    }
}

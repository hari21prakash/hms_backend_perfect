
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Options;

namespace HospitalManagement.Api.Services;

public sealed record EmailMessage(string To, string Subject, string TextBody);

public interface IEmailSender
{
    Task SendAsync(EmailMessage message, CancellationToken cancellationToken);
}

public class ResendOptions
{
    public const string SectionName = "Resend";

    public string? ApiKey { get; set; }
    public string? FromEmail { get; set; }
}

public sealed class ResendEmailSender(
    HttpClient httpClient,
    IOptions<ResendOptions> options) : IEmailSender
{
    public async Task SendAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        var settings = options.Value;

        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new InvalidOperationException("Resend API key is not configured.");

        if (string.IsNullOrWhiteSpace(settings.FromEmail))
            throw new InvalidOperationException("Resend sender email is not configured.");

        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.resend.com/emails");

        request.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", settings.ApiKey);

        request.Content = JsonContent.Create(new
        {
            from = settings.FromEmail,
            to = new[] { message.To },
            subject = message.Subject,
            text = message.TextBody
        });

        using var response = await httpClient.SendAsync(request, cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            var errorBody = await response.Content.ReadAsStringAsync(cancellationToken);

            throw new HttpRequestException(
                $"Resend email failed. Status: {(int)response.StatusCode}. Response: {errorBody}");
        }
    }
}

/// <summary>
/// Used when no email sender is configured.
/// In Development, logs the message for testing.
/// In other environments, never logs the reset link.
/// </summary>
public sealed class LoggingEmailSender(
    IHostEnvironment environment,
    ILogger<LoggingEmailSender> logger) : IEmailSender
{
    public Task SendAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        if (environment.IsDevelopment())
        {
            logger.LogInformation(
                "E-mail is not configured, so this message was NOT sent. To: {To}{NewLine}Subject: {Subject}{NewLine}{Body}",
                message.To,
                Environment.NewLine,
                message.Subject,
                message.TextBody);
        }
        else
        {
            logger.LogWarning(
                "E-mail is not configured, so a message to {To} was NOT sent.",
                Mask(message.To));
        }

        return Task.CompletedTask;
    }

    public static string Mask(string address)
    {
        var at = address.IndexOf('@');
        return at <= 1 ? "***" : $"{address[0]}***{address[at..]}";
    }
}

public interface IEmailQueue
{
    bool TryEnqueue(EmailMessage message);
}

public sealed class ChannelEmailQueue : IEmailQueue
{
    public const int Capacity = 500;

    private readonly Channel<EmailMessage> _channel =
        Channel.CreateBounded<EmailMessage>(
            new BoundedChannelOptions(Capacity)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true
            });

    public bool TryEnqueue(EmailMessage message) =>
        _channel.Writer.TryWrite(message);

    public ChannelReader<EmailMessage> Reader => _channel.Reader;
}

public sealed class EmailDispatchService(
    ChannelEmailQueue queue,
    IEmailSender sender,
    ILogger<EmailDispatchService> logger) : BackgroundService
{
    private const int Attempts = 3;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var mode = sender switch
        {
            ResendEmailSender => "Resend API",
            _ => "not configured (messages are not delivered)"
        };

        logger.LogInformation("E-mail sending: {Mode}", mode);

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

    private async Task DeliverAsync(
        EmailMessage message,
        CancellationToken cancellationToken)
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
                logger.LogWarning(
                    exception,
                    "Sending an e-mail to {To} failed (attempt {Attempt} of {Attempts})",
                    LoggingEmailSender.Mask(message.To),
                    attempt,
                    Attempts);

                if (attempt < Attempts)
                    await Task.Delay(TimeSpan.FromSeconds(attempt * 5), cancellationToken);
            }
        }

        logger.LogError(
            "Giving up sending an e-mail to {To} after {Attempts} attempts",
            LoggingEmailSender.Mask(message.To),
            Attempts);
    }
}

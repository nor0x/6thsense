using System.Net.Http.Json;
using Microsoft.Extensions.Options;

namespace SixthSense.Hosting;

public sealed class EmailOptions
{
    /// <summary>Sender, e.g. <c>6thsense &lt;login@6thsen.se&gt;</c>. The domain must be verified with the provider.</summary>
    public string From { get; set; } = "6thsense <login@6thsen.se>";
    public ResendOptions Resend { get; set; } = new();
}

public sealed class ResendOptions
{
    /// <summary>Resend API key (re_…). When empty, emails are written to the log instead of sent.</summary>
    public string? ApiKey { get; set; }
}

public sealed record EmailMessage(string To, string Subject, string Html, string Text);

public interface IEmailSender
{
    Task SendAsync(EmailMessage message, CancellationToken ct);
}

/// <summary>Sends mail through the Resend HTTP API (https://resend.com/docs/api-reference/emails/send-email).</summary>
public sealed class ResendEmailSender(HttpClient http, IOptions<EmailOptions> options, ILogger<ResendEmailSender> logger) : IEmailSender
{
    public async Task SendAsync(EmailMessage message, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.resend.com/emails")
        {
            Content = JsonContent.Create(new { from = options.Value.From, to = new[] { message.To }, subject = message.Subject, html = message.Html, text = message.Text }),
        };
        request.Headers.Authorization = new("Bearer", options.Value.Resend.ApiKey);
        using var response = await http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            logger.LogError("Resend rejected email ({Status}): {Body}", (int)response.StatusCode, await response.Content.ReadAsStringAsync(ct));
            response.EnsureSuccessStatusCode();
        }
    }
}

/// <summary>Development fallback: logs the email (including the magic link) instead of sending it.</summary>
public sealed class LogEmailSender(ILogger<LogEmailSender> logger) : IEmailSender
{
    public Task SendAsync(EmailMessage message, CancellationToken ct)
    {
        logger.LogWarning("Email not sent (no Email:Resend:ApiKey configured). To: {To}\nSubject: {Subject}\n{Text}", message.To, message.Subject, message.Text);
        return Task.CompletedTask;
    }
}

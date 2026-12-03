using System.Net;
using System.Net.Http.Json;
using System.Net.Mail;
using System.Text.Encodings.Web;
using BitSprint.Data;
using Microsoft.AspNetCore.Identity;

namespace BitSprint.Components.Account;

internal sealed class MailpitEmailSender : IEmailSender<ApplicationUser>, IDisposable
{
    private readonly HttpClient? client;
    private readonly Uri? sendEndpoint;

    public MailpitEmailSender(IHostEnvironment environment, IConfiguration configuration)
    {
        if (!environment.IsDevelopment()
            || !Uri.TryCreate(configuration["Mailpit:BaseUrl"], UriKind.Absolute, out var endpoint)
            || endpoint.Scheme is not ("http" or "https")
            || !IPAddress.TryParse(endpoint.IdnHost, out var address)
            || !IPAddress.IsLoopback(address)
            || endpoint.UserInfo.Length != 0
            || endpoint.AbsolutePath != "/"
            || endpoint.Query.Length != 0
            || endpoint.Fragment.Length != 0)
        {
            return;
        }

        sendEndpoint = new Uri(endpoint, "/api/v1/send");
        client = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false
        })
        {
            Timeout = TimeSpan.FromSeconds(5)
        };
    }

    public Task SendConfirmationLinkAsync(ApplicationUser user, string email, string confirmationLink) =>
        SendLinkAsync(email, "Confirm your BitSprint account", "Confirm your account", confirmationLink);

    public Task SendPasswordResetLinkAsync(ApplicationUser user, string email, string resetLink) =>
        SendLinkAsync(email, "Reset your BitSprint password", "Reset your password", resetLink);

    public Task SendPasswordResetCodeAsync(ApplicationUser user, string email, string resetCode) =>
        SendAsync(email, "Reset your BitSprint password",
            $"<p>Your password reset code is {HtmlEncoder.Default.Encode(WebUtility.HtmlDecode(resetCode))}.</p>");

    private Task SendLinkAsync(string email, string subject, string label, string encodedLink)
    {
        var link = WebUtility.HtmlDecode(encodedLink);
        if (!Uri.TryCreate(link, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https")
            || !uri.IsLoopback
            || uri.UserInfo.Length != 0)
        {
            throw DeliveryFailed();
        }

        return SendAsync(email, subject, $"<p><a href=\"{HtmlEncoder.Default.Encode(link)}\">{label}</a></p>");
    }

    private async Task SendAsync(string email, string subject, string html)
    {
        if (client is null || sendEndpoint is null
            || !MailAddress.TryCreate(email, out var recipient)
            || !string.Equals(recipient.Address, email, StringComparison.Ordinal)
            || !string.Equals(recipient.Host, "example.invalid", StringComparison.OrdinalIgnoreCase))
        {
            throw DeliveryFailed();
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, sendEndpoint)
        {
            Content = JsonContent.Create(new
            {
                From = new { Email = "no-reply@example.invalid" },
                To = new[] { new { Email = recipient.Address } },
                Subject = subject,
                HTML = html
            })
        };

        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            if (!response.IsSuccessStatusCode)
            {
                throw DeliveryFailed();
            }
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException)
        {
            // Keep transport diagnostics and any provider content out of account errors.
            throw DeliveryFailed();
        }
    }

    private static InvalidOperationException DeliveryFailed() =>
        new("Could not send mail to local Mailpit.");

    public void Dispose() => client?.Dispose();
}

using System.Diagnostics.CodeAnalysis;
using System.Net.Mail;

namespace BitSprint.Components.Account;

internal static class AccountEmailAddress
{
    internal static bool TryParseBareMailbox(string email, [NotNullWhen(true)] out MailAddress? mailbox)
    {
        return MailAddress.TryCreate(email, out mailbox)
            && string.Equals(mailbox.Address, email, StringComparison.Ordinal)
            // MailAddress accepts these forms, but Mailpit's address parser rejects them.
            && mailbox.User is not "\"\""
            && !mailbox.User.EndsWith('.')
            && !mailbox.Host.EndsWith('.');
    }
}
